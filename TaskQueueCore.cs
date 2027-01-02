using System;
using System.Collections.Generic;
using System.Threading;

// 任务队列核心（纯逻辑，不碰界面/系统）：
// 一批指令从进门起就是一个带元数据的任务对象，分类、过期、调度规则只在这里算一次，
// MQTT 与文件两条通道共用。执行、回执、输出都挂在任务对象上，不再用全局变量串批。
//
// 多智能体并发模型（v2.0.0）：
// - 调度器可同时派发多批（不同智能体并行）；同一智能体同时只跑一批，
//   且只派发该智能体在队列里的队头批次，后批绝不越过前批（保序）。
// - 批次内部仍按指令顺序逐条执行，但每条指令只取它所属资源域的锁，
//   不整批占一把大锁：只读（status/capture/sleep）无锁，输入类共用输入锁，
//   ps 用 shell 锁，esp32 / airplay 各用独立锁。混合批次逐条换锁。
// - 同域跨智能体排队用 FairDomainLock 按智能体轮转，防一个智能体
//   连发同域指令占满该域、饿死其他智能体。
// - 暂停只挡输入域指令：纯输入批次留在队列里不派发（不拒绝、过期照旧）；
//   含非输入指令的批次照常派发，非输入指令照常执行，输入指令在批内等恢复。
enum BatchKind
{
    Empty,      // 没有有效指令：立即丢弃回执，绝不留队
    StatusOnly, // 只有 status：走独立只读通道，不进普通执行队列
    ReadOnly,   // capture / esp32 status / airplay status|diag 等只读指令：暂停时放行
    Input       // 含非只读指令（点击/ps/esp32 动作/投屏启停等）；仅作粗分类与日志用，
                // 真正的互斥与暂停门禁按每条指令的资源域（CommandDomain）判定
}

// 指令的资源域：决定逐条取哪把锁、暂停时是否放行、超时隔离影响哪一域。
enum CommandDomain
{
    None,    // status / capture / sleep / 未知指令：无锁并行（未知指令执行时直接 FAIL）
    Input,   // click/rclick/dblclick/drag/scroll/move/type/key：共用输入锁，暂停时等待
    Shell,   // ps：shell 锁，可与输入并行，与其他 ps 串行
    Esp32,   // esp32 全部子指令（含 status）：独立锁，避免与板子指令交错
    AirPlay  // airplay 全部子指令（含 status/diag）：独立锁，避免启停与探测交错
}

class BatchTask
{
    public string Id;                 // #id 去重标识，可为 null
    public string Source;             // ch:<通道>:<智能体id> / queue:<文件名> / cmd-file
    public string AgentKey;           // 智能体标识（由 Source 派生，见 SchedulerCore.AgentKeyOfSource）；
                                      // 同一 AgentKey 的批次严格保序、同时只跑一批
    public long Seq;                  // 入队序号（调度器在入队时赋值），保序与快照排序用
    public string Raw;                // 解密/验签后的批次原文
    public List<string> Commands;     // 解析后的指令（只解析一次）
    public int TimeoutMs;             // #timeout（ps 用）
    public bool KeepFocus;
    public bool WaitUser;
    public BatchKind Kind;
    public DateTime EnqueuedUtc;      // 入队时间
    public DateTime ExpiresUtc;       // 过期时间（入队+300s 与 #ts+300s 取早）
    public int ConnectionId;          // MQTT 连接代次；文件任务为 0。旧连接的任务不执行
    public int Epoch;                 // 调度代次；模式切换后旧代次任务不执行
    public bool Queued;               // 是否已占去重名额（重复批次丢弃时不能误删原任务名额）
    public string OutText;            // 本批输出（随任务走，不串批）
    public string ShotBase64;         // 本批截图（随任务走）
    public string Receipt;            // 回执文本，执行/丢弃后填
    public string DropResult;         // empty/duplicate/expired/queue-full/dropped/cleared，非空表示未执行被丢弃
    public Action<BatchTask> Reply;   // 回执出口（MQTT 发布 / 写 done 文件），由通道注入
    public bool UserWaitTimedOut;     // 等用户停手超时后，本批后续输入指令直接失败不再干等
    public bool ExpiredWhileWaiting;  // 暂停/等域锁期间过期：本批剩余指令全部直接失败，不执行陈旧指令
    public volatile bool CancelRequested; // 已派发但还没真正执行任何指令时被清理/切换取消
    public string CancelResult;       // cleared / dropped（与 CancelRequested 配套）
    public string CancelDetail;
    public volatile bool StartedAnyCommand; // 已有指令真正开始执行（拿到域锁并启动工作线程）
}

static class SchedulerCore
{
    // 队列上限：正常一轮就几批，64 已经很宽。超限直接回执 queue-full，
    // 不无声堆积到几百条、恢复后挨个执行陈旧指令。
    public const int MaxQueuedTasks = 64;
    public const int MaxStatusTasks = 16;
    // 排队有效期与 #ts 防重放窗口同为 300 秒。
    public const int QueueTtlSeconds = 300;
    // 同时执行的批次上限（普通队列 / status 独立通道）。域锁保证同域串行，
    // 这里再兜一层总并发，防几十批 capture 同时抓屏把 GDI/内存打满；
    // 超出的批次留在队列里按原规则过期，不无声堆积。
    public const int MaxConcurrentBatches = 16;
    public const int MaxConcurrentStatus = 8;

    public static bool IsInputCommandName(string t)
    {
        string[] names = new string[] { "click", "rclick", "dblclick", "drag", "scroll", "move", "type", "key" };
        foreach (string n in names)
            if (t == n || t.StartsWith(n + " ")) return true;
        return false;
    }

    // 指令所属资源域。esp32/airplay 的只读子指令（status/diag）也归各自域：
    // 它们要碰板子连接/投屏进程状态，与同域动作指令交错会读到中间态；
    // 暂停时照常放行（暂停只挡 Input 域），只是同域内串行。
    public static CommandDomain DomainOf(string t)
    {
        if (t == null) return CommandDomain.None;
        if (IsInputCommandName(t)) return CommandDomain.Input;
        if (t == "ps" || t.StartsWith("ps ")) return CommandDomain.Shell;
        if (t == "esp32" || t.StartsWith("esp32 ")) return CommandDomain.Esp32;
        if (t == "airplay" || t.StartsWith("airplay ")) return CommandDomain.AirPlay;
        return CommandDomain.None; // status / capture / sleep / 未知指令
    }

    public static string DomainName(CommandDomain d)
    {
        switch (d)
        {
            case CommandDomain.Input: return "input";
            case CommandDomain.Shell: return "shell";
            case CommandDomain.Esp32: return "esp32";
            case CommandDomain.AirPlay: return "airplay";
            default: return "none";
        }
    }

    // 只读指令：不改变电脑/手机/投屏状态。sleep 只是等待，算只读（暂停时放行无副作用）。
    public static bool IsReadOnlyCommand(string t)
    {
        if (t == "status" || t == "capture" || t.StartsWith("capture ")) return true;
        if (t == "sleep" || t.StartsWith("sleep ")) return true;
        if (t == "esp32 status") return true;
        if (t == "airplay status" || t == "airplay diag") return true;
        return false;
    }

    public static BatchKind Classify(List<string> commands)
    {
        if (commands == null || commands.Count == 0) return BatchKind.Empty;
        bool allStatus = true;
        bool allReadOnly = true;
        foreach (string c in commands)
        {
            if (c != "status") allStatus = false;
            if (!IsReadOnlyCommand(c)) allReadOnly = false;
        }
        if (allStatus) return BatchKind.StatusOnly;
        if (allReadOnly) return BatchKind.ReadOnly;
        return BatchKind.Input;
    }

    // 智能体标识派生：通道注入的 Source 格式为 ch:<通道>:<智能体id>，
    // 同一智能体走任何通道都是同一智能体，取智能体id（第二个冒号之后全部，
    // 防 id 里带冒号时被截断）。非 ch: 来源（旧文件队列 queue:<文件名>、
    // cmd-file 等）按冒号前前缀归为一个智能体，保持旧串行语义不乱序。
    public static string AgentKeyOfSource(string source)
    {
        if (string.IsNullOrEmpty(source)) return "-";
        if (source.StartsWith("ch:"))
        {
            int second = source.IndexOf(':', 3);
            if (second >= 0 && second + 1 < source.Length)
                return source.Substring(second + 1);
            return source;
        }
        int colon = source.IndexOf(':');
        return colon > 0 ? source.Substring(0, colon) : source;
    }

    public static string AgentKeyOf(BatchTask task)
    {
        if (task == null) return "-";
        if (!string.IsNullOrEmpty(task.AgentKey)) return task.AgentKey;
        return AgentKeyOfSource(task.Source);
    }

    public static bool HasInputCommand(List<string> commands)
    {
        if (commands == null) return false;
        foreach (string c in commands)
            if (DomainOf(c) == CommandDomain.Input) return true;
        return false;
    }

    public static bool HasNonInputCommand(List<string> commands)
    {
        if (commands == null) return false;
        foreach (string c in commands)
            if (DomainOf(c) != CommandDomain.Input) return true;
        return false;
    }

    // 纯输入批次：暂停时整批留队不派发；输入域被超时僵尸占用时同样留队
    // （含非输入指令的混合批次照常派发，非输入部分先跑、输入指令快速失败）。
    public static bool IsAllInputCommands(List<string> commands)
    {
        return commands != null && commands.Count > 0 && !HasNonInputCommand(commands);
    }

    public static bool IsExpired(BatchTask task, DateTime nowUtc)
    {
        return nowUtc > task.ExpiresUtc;
    }

    public static bool CanEnqueue(int queuedCount, BatchKind kind)
    {
        int cap = kind == BatchKind.StatusOnly ? MaxStatusTasks : MaxQueuedTasks;
        return queuedCount < cap;
    }

    // 调度派发选择（普通队列）：先把过期任务挑出来丢弃，再选本轮可派发的批次。
    // 规则集中在这里，调用方持调度锁、负责移除过期与派发选中批次：
    // - 同一智能体同时只跑一批，且只派发它在队列里的队头批次，后批不越过前批；
    //   队头因暂停/僵尸/域饱和暂不能派发时，该智能体的后批同样等（保序优先）。
    // - 暂停或输入域僵尸隔离时，纯输入批次留队；含非输入指令的批次照常派发。
    // - 首条指令的域已饱和（有人持有且已有人排队）时暂不派发，留在队列里
    //   等域空出来再派，免得派发名额被等锁的批次占满、其他域批次派不出去；
    //   输入域僵尸时混合批次例外（输入指令会快速失败，不会真去等锁）。
    // - 最多派发 maxPick 批（总并发上限由调用方换算）。
    // 返回要派发的下标（升序），expiredIndices 是要丢弃的过期任务下标。
    public static List<int> ChooseDispatchIndices(List<BatchTask> queue,
        HashSet<string> runningAgents, bool paused, bool inputZombie,
        HashSet<CommandDomain> saturatedDomains, int maxPick,
        DateTime nowUtc, out List<int> expiredIndices)
    {
        expiredIndices = new List<int>();
        var expiredSet = new HashSet<int>();
        for (int i = 0; i < queue.Count; i++)
            if (IsExpired(queue[i], nowUtc)) { expiredIndices.Add(i); expiredSet.Add(i); }
        var picks = new List<int>();
        if (maxPick <= 0) return picks;
        var seenAgents = new HashSet<string>();
        if (runningAgents != null)
            foreach (string a in runningAgents) seenAgents.Add(a);
        for (int i = 0; i < queue.Count && picks.Count < maxPick; i++)
        {
            if (expiredSet.Contains(i)) continue;
            string agent = AgentKeyOf(queue[i]);
            if (seenAgents.Contains(agent)) continue;
            seenAgents.Add(agent); // 该智能体的队头就是这一批，后批本轮不看
            List<string> cmds = queue[i].Commands;
            if ((paused || inputZombie) && IsAllInputCommands(cmds)) continue;
            if (cmds != null && cmds.Count > 0 && saturatedDomains != null)
            {
                CommandDomain first = DomainOf(cmds[0]);
                if (first != CommandDomain.None && saturatedDomains.Contains(first) &&
                    !(inputZombie && first == CommandDomain.Input))
                    continue;
            }
            picks.Add(i);
        }
        return picks;
    }

    // 用户手动清理：把普通队列与 status 队列里尚未执行的任务全部摘出返回，
    // 调用方负责回执 cleared。正在执行的任务已被执行器取走、不在队列里，
    // 天然不受影响；清理后队列为空，新任务照常入队。调用方须持调度锁，
    // 与入队/出队互斥，保证同一任务只被摘一次、只回执一次。
    public static List<BatchTask> DrainQueues(List<BatchTask> queue, List<BatchTask> statusQueue)
    {
        var cleared = new List<BatchTask>();
        cleared.AddRange(queue);
        cleared.AddRange(statusQueue);
        queue.Clear();
        statusQueue.Clear();
        return cleared;
    }

    // 每条指令的截止时间（毫秒）。ps 沿用批次 #timeout；天然慢的指令
    // （esp32 scan/connect、airplay install/diag/start）给足时间不误杀；
    // 其余给合理默认值。超时后执行器回执 FAIL 并隔离该指令（见执行器说明），
    // 不让单条指令无限挂住队列。
    public static int CommandTimeoutMs(string t, int psTimeoutMs)
    {
        string[] p = t.Split(new char[] { ' ' }, 3);
        string name = p.Length > 0 ? p[0] : "";
        if (name == "ps") return Math.Max(1000, psTimeoutMs);
        if (name == "sleep")
        {
            int ms;
            if (p.Length >= 2 && int.TryParse(p[1], out ms))
                return Math.Max(1000, Math.Min(605000, ms + 5000));
            return 10000;
        }
        if (name == "status") return 10000;
        if (name == "capture") return 15000;
        if (name == "esp32")
        {
            string sub = t.Length > 6 ? t.Substring(6).Trim() : "";
            if (sub == "status") return 10000;
            if (sub == "scan") return 20000;                    // 扫描本身 10 秒
            if (sub == "connect" || sub.StartsWith("connect ") ||
                sub == "pair" || sub.StartsWith("pair ")) return 120000; // 扫描+连接+重试
            return 60000; // 普通板子指令：6 秒回复超时+重建重试，内部已有界
        }
        if (name == "airplay")
        {
            string sub = p.Length >= 2 ? p[1].ToLowerInvariant() : "";
            if (sub == "status") return 10000;
            if (sub == "install") return 600000; // 下载组件包，慢网络给 10 分钟
            if (sub == "diag") return 120000;    // 多条 netsh/powershell 探测
            if (sub == "start") return 90000;    // 两次启动尝试各等初始化 20 秒
            return 30000;
        }
        if (name == "type" || name == "key") return 15000;
        if (IsInputCommandName(t)) return 10000;
        return 30000;
    }
}

// 按智能体轮转的公平域锁：同一资源域同时只让一个持有者执行，
// 排队者里优先放行与上一任持有者不同的智能体（同智能体连发同域指令
// 必须让其他智能体先插一轮），同智能体之间按到达顺序。
// 释放不绑线程（令牌制）：指令超时隔离时，令牌可转交僵尸工作线程，
// 由它真正结束时释放，期间同域指令排队等待、绝不与僵尸交错。
class FairDomainLock
{
    class Waiter
    {
        public string Agent;
        public readonly ManualResetEvent GrantedEvent = new ManualResetEvent(false);
        public bool Granted;
    }

    readonly object Gate = new object();
    readonly List<Waiter> Waiters = new List<Waiter>();
    bool Held;
    string HolderAgent;
    string LastServedAgent;

    // 释放回调（调度器唤醒用）：在锁外调用，避免回调里再拿调度锁与域锁顺序打架。
    public Action OnReleased;

    public bool IsHeld { get { lock (Gate) return Held; } }
    public int WaiterCount { get { lock (Gate) return Waiters.Count; } }
    public string Holder { get { lock (Gate) return HolderAgent; } }

    // 饱和 = 有人持有且已有人排队；调度器据此暂缓派发同域队头批次。
    public bool IsSaturated { get { lock (Gate) return Held && Waiters.Count > 0; } }

    public DomainLockToken Acquire(string agent, Func<bool> shouldAbort)
    {
        Waiter waiter;
        lock (Gate)
        {
            if (!Held && Waiters.Count == 0)
            {
                Held = true;
                HolderAgent = agent;
                LastServedAgent = agent;
                return new DomainLockToken(this, agent);
            }
            waiter = new Waiter { Agent = agent };
            Waiters.Add(waiter);
        }
        while (true)
        {
            if (waiter.GrantedEvent.WaitOne(200))
            {
                // 所有权在 Release 选人时已转交（Held 保持 true、Holder 已改）。
                return new DomainLockToken(this, agent);
            }
            if (shouldAbort != null && shouldAbort())
            {
                lock (Gate)
                {
                    if (waiter.Granted)
                        return new DomainLockToken(this, agent); // 刚被选中，按已拿到处理
                    Waiters.Remove(waiter);
                }
                return null;
            }
        }
    }

    // 不排队尝试：域空闲且无人排队才拿到（不插队）。心跳类后台动作专用。
    public bool TryAcquire(string agent, out DomainLockToken token)
    {
        lock (Gate)
        {
            if (!Held && Waiters.Count == 0)
            {
                Held = true;
                HolderAgent = agent;
                LastServedAgent = agent;
                token = new DomainLockToken(this, agent);
                return true;
            }
        }
        token = null;
        return false;
    }

    internal void ReleaseToken(DomainLockToken token)
    {
        Waiter next = null;
        lock (Gate)
        {
            if (token.Released) return;
            token.Released = true;
            if (Waiters.Count == 0)
            {
                Held = false;
                HolderAgent = null;
            }
            else
            {
                // 轮转：优先最早到达的、与上一任持有者不同的智能体；
                // 全是同一智能体时按到达顺序取队头。
                int pick = 0;
                for (int i = 0; i < Waiters.Count; i++)
                {
                    if (Waiters[i].Agent != LastServedAgent) { pick = i; break; }
                }
                next = Waiters[pick];
                Waiters.RemoveAt(pick);
                next.Granted = true;
                HolderAgent = next.Agent;
                LastServedAgent = next.Agent;
                // Held 保持 true：所有权直接转交，不留空窗给新来者插队。
            }
        }
        if (next != null) next.GrantedEvent.Set();
        Action cb = OnReleased;
        if (cb != null) { try { cb(); } catch { } }
    }
}

class DomainLockToken : IDisposable
{
    readonly FairDomainLock Owner;
    public readonly string Agent;
    internal bool Released;

    internal DomainLockToken(FairDomainLock owner, string agent)
    {
        Owner = owner;
        Agent = agent;
    }

    // 幂等、任意线程可调用（超时隔离时由僵尸线程释放）。
    public void Release() { Owner.ReleaseToken(this); }
    public void Dispose() { Release(); }
}
