using System;
using System.Collections.Generic;

// 任务队列核心（纯逻辑，不碰界面/系统）：
// 一批指令从进门起就是一个带元数据的任务对象，分类、过期、调度规则只在这里算一次，
// MQTT 与文件两条通道共用。执行、回执、输出都挂在任务对象上，不再用全局变量串批。
enum BatchKind
{
    Empty,      // 没有有效指令：立即丢弃回执，绝不留队
    StatusOnly, // 只有 status：走独立只读通道，不进普通执行队列
    ReadOnly,   // capture / esp32 status / airplay status|diag 等只读指令：暂停时放行
    Input       // 点击/输入/ps/esp32 动作/投屏启停等：严格串行、暂停时留队
}

class BatchTask
{
    public string Id;                 // #id 去重标识，可为 null
    public string Source;             // mqtt / queue:<文件名> / cmd-file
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
}

static class SchedulerCore
{
    // 队列上限：正常一轮就几批，64 已经很宽。超限直接回执 queue-full，
    // 不无声堆积到几百条、恢复后挨个执行陈旧指令。
    public const int MaxQueuedTasks = 64;
    public const int MaxStatusTasks = 16;
    // 排队有效期与 #ts 防重放窗口同为 300 秒。
    public const int QueueTtlSeconds = 300;

    static bool IsInputCommandName(string t)
    {
        string[] names = new string[] { "click", "rclick", "dblclick", "drag", "scroll", "move", "type", "key" };
        foreach (string n in names)
            if (t == n || t.StartsWith(n + " ")) return true;
        return false;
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

    public static bool IsExpired(BatchTask task, DateTime nowUtc)
    {
        return nowUtc > task.ExpiresUtc;
    }

    public static bool CanEnqueue(int queuedCount, BatchKind kind)
    {
        int cap = kind == BatchKind.StatusOnly ? MaxStatusTasks : MaxQueuedTasks;
        return queuedCount < cap;
    }

    // 调度选择（普通队列）：先把过期任务挑出来丢弃，再选下一批执行。
    // 规则集中在这里：不暂停时严格按顺序取队头；暂停时只放行只读批次
    // （越过队头，输入批次相对顺序不变）；输入执行被超时僵尸指令隔离时
    // 同样只放行只读。返回要执行的下标（-1=本轮无可执行），expiredIndices
    // 是要丢弃的过期任务下标（调用方负责移除并回执）。
    public static int ChooseIndex(List<BatchTask> queue, bool paused, bool inputBlocked,
        DateTime nowUtc, out List<int> expiredIndices)
    {
        expiredIndices = new List<int>();
        for (int i = 0; i < queue.Count; i++)
            if (IsExpired(queue[i], nowUtc)) expiredIndices.Add(i);
        bool onlyReadOnly = paused || inputBlocked;
        for (int i = 0; i < queue.Count; i++)
        {
            if (expiredIndices.Contains(i)) continue;
            if (!onlyReadOnly) return i;
            if (queue[i].Kind == BatchKind.ReadOnly) return i;
        }
        return -1;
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
