using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Security.Cryptography;

// ESP32 板子蓝牙直连（不经 esp32agent CLI）：走板子固件自带的 CLI 协议
// （esp32-iphone-controller/firmware/hid_bridge/cli_link.cpp + src/cli/cli_proto.c），
// 与 Manina App / esp32agent 共存，板子最多记 4 个已配对电脑，小助手是其中一个。
//   CLI 身份广播服务 ...0010，名字 "CLI ESP32 Agent XXXX"（随机静态地址，不做 BLE bond）
//   cli_in ...0011 写 / cli_out ...0012 通知
//   配对（板子配对窗开着时）：0x01|客户端 X25519 公钥|客户端 id -> 0x81|板子公钥|板子 id|MAC
//   会话：0x02|客户端 id|客户端 nonce -> 0x82|板子 nonce|板子 id|MAC
//   数据帧：type|ctr u32le|AES-128-GCM 密文|tag(12)，明文 'c'+"<id> <命令>"，回复 'r'+"<id> ok"
// .NET Framework 没有 X25519 / AES-GCM，下面手写（BigInteger 蒙哥马利梯 + AES-ECB 拼 GCM）。
partial class MuseHelper
{
    static readonly Guid Esp32Svc = new Guid("6e400001-a9e8-4b1b-9c39-6d6f8a3c0010");
    static readonly Guid Esp32In = new Guid("6e400001-a9e8-4b1b-9c39-6d6f8a3c0011");
    static readonly Guid Esp32Out = new Guid("6e400001-a9e8-4b1b-9c39-6d6f8a3c0012");
    static string Esp32StateFile { get { return Path.Combine(AppDir, "esp32-ble-state.txt"); } }

    static readonly object Esp32Lock = new object();
    static BluetoothLEDevice Esp32Device = null;
    static GattSession Esp32Session = null;
    static int Esp32Mtu = 0;
    static GattCharacteristic Esp32InChar = null;
    // 通知特征必须常驻引用：以前 outChar 只是连接函数的局部变量，连完函数返回、RCW 被 GC 回收后
    // ValueChanged 就不再回调（现象：welcome/reply/第一帧 status 收到，之后 1Hz 状态全收不到，
    // 指令超时；同一板子同一 Windows 用 bleak 能连续收到全部通知，2026-12-27 实测）。
    static GattCharacteristic Esp32OutChar = null;
    static Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> Esp32OutHandler = null;
    static BlockingCollection<byte[]> Esp32Inbox = null;
    static byte[] Esp32C2b = null, Esp32B2c = null;
    static uint Esp32TxCtr = 0, Esp32RxCtr = 0;
    static int Esp32NextId = 1;
    static string Esp32BoardName = "";
    static string Esp32LastStatus = "";
    // 状态帧日志限速：板子 1Hz 推状态，不能每帧写一行日志（会把日志和界面刷屏）
    static long Esp32StatusLogTick = 0;
    static int Esp32StatusFramesSinceLog = 0;
    // 界面/托盘显示用：未连接 / 已连接 xxx / 连接失败：原因
    static volatile string Esp32StateText = "未连接";

    static string Esp32StatusLine()
    {
        return Esp32StateText + (Esp32BoardName.Length > 0 ? "（" + Esp32BoardName + "）" : "");
    }

    // 自动重连（必须有：板子断了鼠标移动指令就发不到板子、控制不了手机）：
    // 启动自动连上次选中的板子；意外断线最多自动重试 3 次（间隔 5/15 秒），
    // 3 次失败就停，状态如实显示重连失败，不再无限重试；
    // 用户手动点连接（或配对连接）时重新计数。手动断开同样停自动重连。
    static volatile bool Esp32ManualDisconnect = false;
    const int Esp32AutoReconnectMax = 3;
    static volatile int Esp32AutoReconnectAttempts = 0;
    static volatile string Esp32LastResult = "";
    // 最近一次 ping 成功时刻：内部验证 ping 去重用，正常已连接不周期 ping。
    static DateTime Esp32LastPingOkAt = DateTime.MinValue;
    static string Esp32LastPingReply = "";
    static bool Esp32AutoReconnectStarted = false;
    // 心跳保活：板子已连接且空闲满 20 秒，发 move 1 0 / move -1 0 净零位移，
    // 让手机画面有变化、投屏帧持续走，防静止画面长时间无帧被回收/假冻结。
    static long Esp32LastCmdTick = 0;
    static bool Esp32HeartbeatStarted = false;

    static volatile bool Esp32LinkDown = false;

    // 连接取消与防叠加：手动/自动/指令三路连接只许一路在跑。
    // 取消靠代次计数：点「取消连接」代次+1，正在跑的连接在各等待点
    // （GATT 查询、等回复、重试间隔）分片检查，200ms 内停下，不再
    // 干等 29 秒超时；取消同时停自动重连，等用户手动再连。
    static volatile int Esp32OpGen = 0;
    [ThreadStatic] static int Esp32ThreadGen;
    [ThreadStatic] static bool Esp32ThreadGenSet;
    static volatile bool Esp32ConnectingFlag = false;
    static volatile string Esp32ConnectingOwner = "";
    static DateTime Esp32LastConnectFailAt = DateTime.MinValue;

    static bool Esp32IsConnecting() { return Esp32ConnectingFlag; }

    static void Esp32BeginOp()
    {
        if (!Esp32ThreadGenSet) { Esp32ThreadGen = Esp32OpGen; Esp32ThreadGenSet = true; }
    }
    static void Esp32EndOp() { Esp32ThreadGenSet = false; }
    static void Esp32CheckCancel()
    {
        if (Esp32ThreadGenSet && Esp32ThreadGen != Esp32OpGen)
            throw new OperationCanceledException("已取消连接");
    }
    static bool Esp32IsCancel(Exception ex)
    {
        return ex is OperationCanceledException ||
               (ex != null && ex.Message != null && ex.Message.IndexOf("已取消") >= 0);
    }
    static void Esp32SleepCancel(int ms)
    {
        int left = ms;
        while (left > 0)
        {
            Esp32CheckCancel();
            int slice = Math.Min(100, left);
            Thread.Sleep(slice);
            left -= slice;
        }
        Esp32CheckCancel();
    }

    // 界面「取消连接」/指令取消入口：立即停尝试并停自动重连。
    static void Esp32CancelConnect()
    {
        Esp32ManualDisconnect = true;
        Esp32AutoReconnectAttempts = 0;
        Interlocked.Increment(ref Esp32OpGen);
        Esp32StateText = "已取消";
        Esp32LastResult = "已取消连接，自动重连已停；点「连接选中板子」恢复";
        Log("esp32 connect cancel requested");
    }

    // 连接门：同一时刻只一路连接。自动重连撞上已有连接直接让路（不计数）；
    // 手动/指令等当前这路结束（有界等待、可取消），连上了就直接用，
    // 不再三路排队叠加、每路各跑 29 秒。
    static readonly object Esp32GateLock = new object();
    static bool Esp32TryBeginConnect(string owner)
    {
        lock (Esp32GateLock)
        {
            if (Esp32ConnectingFlag) return false;
            Esp32ConnectingFlag = true;
            Esp32ConnectingOwner = owner;
            return true;
        }
    }
    static void Esp32EndConnect()
    {
        lock (Esp32GateLock) { Esp32ConnectingFlag = false; Esp32ConnectingOwner = ""; }
    }
    static void Esp32WaitConnectGate(string owner, int waitMs)
    {
        Esp32BeginOp();
        var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (true)
        {
            Esp32CheckCancel();
            if (Esp32TryBeginConnect(owner)) return;
            if (DateTime.UtcNow >= deadline)
                throw new Exception("已有连接进行中（" + Esp32ConnectingOwner + "），稍后再试");
            Thread.Sleep(200);
        }
    }

    // 真实连接状态：有会话密钥还不够，GATT 链路断了就是断了，
    // 不能界面显示已连接、指令却发不出去（假已连接）。
    static bool Esp32IsConnected()
    {
        lock (Esp32Lock)
        {
            if (Esp32C2b == null || Esp32LinkDown) return false;
            try
            {
                if (Esp32Device != null &&
                    Esp32Device.ConnectionStatus != BluetoothConnectionStatus.Connected)
                    return false;
            }
            catch { return false; }
            return true;
        }
    }

    static bool Esp32HasSelectedBoard()
    {
        var state = Esp32LoadState();
        string sel;
        return state.TryGetValue("selected", out sel) &&
               state.ContainsKey("board." + sel + ".key");
    }

    static void StartEsp32AutoReconnect()
    {
        if (Esp32AutoReconnectStarted) return;
        Esp32AutoReconnectStarted = true;
        var th = new Thread(new ThreadStart(delegate
        {
            int[] backoff = new int[] { 5, 15 };
            while (true)
            {
                if (Esp32ManualDisconnect || Esp32IsConnected() || !Esp32HasSelectedBoard())
                {
                    Esp32AutoReconnectAttempts = 0;
                    Thread.Sleep(2000);
                    continue;
                }
                // 已有连接在跑（手动/指令）：让路等待，不叠加、不计数。
                // 刚失败过也等 5 秒：手动/指令连接失败后自动重连立刻接棒
                // 会把一次失败拖成连续两轮 29 秒。
                if (Esp32IsConnecting() ||
                    (DateTime.UtcNow - Esp32LastConnectFailAt).TotalSeconds < 5)
                {
                    Thread.Sleep(1000);
                    continue;
                }
                if (Esp32AutoReconnectAttempts >= Esp32AutoReconnectMax)
                {
                    // 已重试满 3 次：停住不再重试，等用户手动点连接重新计数
                    Esp32StateText = "重连失败";
                    Thread.Sleep(2000);
                    continue;
                }
                try
                {
                    string r = Esp32ConnectAuto();  // 连上次选中的板子，成功后自动 ping（FinishConnect）
                    Esp32LastResult = r;
                    Log("esp32 auto-reconnect ok: " + r);
                    Esp32AutoReconnectAttempts = 0;
                }
                catch (Exception ex)
                {
                    if (Esp32ManualDisconnect || Esp32IsCancel(ex))
                    {
                        Esp32AutoReconnectAttempts = 0;
                        continue;
                    }
                    Esp32AutoReconnectAttempts++;
                    int n = Esp32AutoReconnectAttempts;
                    Log("esp32 auto-reconnect failed (" + n + "/" + Esp32AutoReconnectMax + "): " + ex.Message);
                    if (n >= Esp32AutoReconnectMax)
                    {
                        Esp32StateText = "重连失败";
                        Esp32LastResult = "自动重连失败：已重试 " + Esp32AutoReconnectMax +
                            " 次（" + ex.Message + "），已停止重试；点「连接选中板子」手动重试";
                        continue;
                    }
                    Esp32StateText = "重连中";
                    Esp32LastResult = "自动重连失败（第 " + n + "/" + Esp32AutoReconnectMax + " 次）：" + ex.Message;
                    int wait = backoff[Math.Min(n - 1, backoff.Length - 1)];
                    // 等待期间每秒检查：手动断开/已连上/手动连接重置计数就立刻停等
                    for (int i = 0; i < wait; i++)
                    {
                        if (Esp32ManualDisconnect || Esp32IsConnected() || Esp32IsConnecting() ||
                            Esp32AutoReconnectAttempts == 0) break;
                        Thread.Sleep(1000);
                    }
                }
            }
        }));
        th.IsBackground = true;
        th.Start();
    }

    // 心跳保活线程：只在板子已连接、没有批次在执行、距上一条板子指令
    // 满 20 秒时发一对净零位移。发之前先抢输入执行锁 InputExecutionLock（抢不到就跳过本轮），
    // 输入批次执行全程持有输入执行锁，所以心跳绝不会插进正常指令中间；
    // 抢到锁后复查连接与空闲状态，再发 move 1 0，隔 300ms 发 move -1 0，
    // 指针回原位。没连板子（纯投屏）时不发任何东西。
    static void StartEsp32Heartbeat()
    {
        if (Esp32HeartbeatStarted) return;
        Esp32HeartbeatStarted = true;
        var th = new Thread(new ThreadStart(delegate
        {
            while (true)
            {
                Thread.Sleep(1000);
                try
                {
                    if (BatchExecuting || Esp32IsConnecting() || Esp32ManualDisconnect) continue;
                    if (!Esp32IsConnected()) continue;
                    long idleMs = unchecked(Environment.TickCount -
                        (int)System.Threading.Interlocked.Read(ref Esp32LastCmdTick));
                    if (idleMs < 20000) continue;
                    if (!System.Threading.Monitor.TryEnter(InputExecutionLock)) continue;
                    try
                    {
                        if (BatchExecuting || !Esp32IsConnected()) continue;
                        Esp32Command("move 1 0");
                        Thread.Sleep(300);
                        Esp32Command("move -1 0");
                    }
                    finally { System.Threading.Monitor.Exit(InputExecutionLock); }
                }
                catch (Exception ex)
                {
                    // 心跳失败和普通指令失败走同一套断开/重连逻辑，状态如实显示；
                    // 这里只记日志，不弹窗、不重试（下个 20 秒空闲周期再说）。
                    Log("esp32 heartbeat failed: " + ex.Message);
                    System.Threading.Interlocked.Exchange(ref Esp32LastCmdTick, Environment.TickCount);
                }
            }
        }));
        th.IsBackground = true;
        th.Start();
    }

    // 手机端状态：板子状态 JSON 的 hid 字段（ok=手机 HID 已连）。
    // 拿不到就返回未知，不显示假数据。
    static string Esp32PhoneStatusText()
    {
        string st = Esp32LastStatus ?? "";
        if (st.IndexOf("\"hid\":\"ok\"") >= 0) return "手机端：HID 已连接";
        if (st.IndexOf("\"hid\":\"off\"") >= 0) return "手机端：HID 未连接";
        return "手机端：未知";
    }

    // ---------- 字节小工具 ----------
    static string Hex(byte[] b)
    {
        var sb = new StringBuilder();
        foreach (byte x in b) sb.Append(x.ToString("x2"));
        return sb.ToString();
    }
    static byte[] Unhex(string s)
    {
        var b = new byte[s.Length / 2];
        for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
        return b;
    }
    static byte[] Concat(params byte[][] parts)
    {
        int n = 0; foreach (var p in parts) n += p.Length;
        var r = new byte[n]; int o = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
        return r;
    }
    static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
        return b;
    }

    // ---------- 加密（与 cli_proto.c 对齐） ----------
    static byte[] HmacSha256(byte[] key, byte[] data)
    {
        using (var h = new HMACSHA256(key)) return h.ComputeHash(data);
    }
    static byte[] Hkdf(byte[] salt, byte[] ikm, byte[] info, int len)
    {
        byte[] prk = HmacSha256(salt, ikm);
        var outb = new List<byte>();
        byte[] t = new byte[0];
        for (int i = 1; outb.Count < len; i++)
        {
            t = HmacSha256(prk, Concat(t, info, new byte[] { (byte)i }));
            outb.AddRange(t);
        }
        return outb.GetRange(0, len).ToArray();
    }
    static byte[] CliMac(byte[] key, string label, params byte[][] parts)
    {
        var all = new List<byte>(Encoding.ASCII.GetBytes(label));
        foreach (var p in parts) all.AddRange(p);
        byte[] full = HmacSha256(key, all.ToArray());
        var r = new byte[16]; Buffer.BlockCopy(full, 0, r, 0, 16);
        return r;
    }
    static bool MacEq(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        int d = 0; for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
        return d == 0;
    }

    // X25519（RFC 7748 蒙哥马利梯，BigInteger 实现）
    static byte[] X25519(byte[] scalar, byte[] u)
    {
        byte[] k = (byte[])scalar.Clone();
        k[0] &= 248; k[31] = (byte)((k[31] & 127) | 64);
        byte[] uu = (byte[])u.Clone();
        uu[31] &= 127;
        BigInteger p = (BigInteger.One << 255) - 19;
        BigInteger x1 = LeToBig(uu);
        BigInteger x2 = BigInteger.One, z2 = BigInteger.Zero, x3 = x1, z3 = BigInteger.One;
        BigInteger a24 = 121665;
        int swap = 0;
        for (int t = 254; t >= 0; t--)
        {
            int bit = (k[t >> 3] >> (t & 7)) & 1;
            swap ^= bit;
            if (swap == 1) { Swap(ref x2, ref x3); Swap(ref z2, ref z3); }
            swap = bit;
            BigInteger a = Mod(x2 + z2, p), aa = Mod(a * a, p);
            BigInteger b = Mod(x2 - z2, p), bb = Mod(b * b, p);
            BigInteger e = Mod(aa - bb, p);
            BigInteger c = Mod(x3 + z3, p), d = Mod(x3 - z3, p);
            BigInteger da = Mod(d * a, p), cb = Mod(c * b, p);
            x3 = Mod((da + cb) * (da + cb), p);
            z3 = Mod(x1 * Mod((da - cb) * (da - cb), p), p);
            x2 = Mod(aa * bb, p);
            z2 = Mod(e * Mod(aa + a24 * e, p), p);
        }
        if (swap == 1) { Swap(ref x2, ref x3); Swap(ref z2, ref z3); }
        BigInteger result = Mod(x2 * BigInteger.ModPow(z2, p - 2, p), p);
        return BigToLe(result, 32);
    }
    static void Swap(ref BigInteger a, ref BigInteger b) { BigInteger t = a; a = b; b = t; }
    static BigInteger Mod(BigInteger v, BigInteger p)
    {
        BigInteger r = v % p;
        return r.Sign < 0 ? r + p : r;
    }
    static BigInteger LeToBig(byte[] le)
    {
        // BigInteger(byte[]) 按小端有符号解释：原样拷贝、末尾补 0 防符号位。
        // 之前把字节倒序拼成大端再喂给它，u 坐标被整体字节翻转（基点 9 变 9<<248），
        // 算出的公钥/共享密钥与板子对不上，配对回复 MAC 校验必失败。
        var buf = new byte[le.Length + 1];
        Buffer.BlockCopy(le, 0, buf, 0, le.Length);
        return new BigInteger(buf);
    }
    static byte[] BigToLe(BigInteger v, int len)
    {
        byte[] be = v.ToByteArray(); // 小端，带符号位
        var r = new byte[len];
        Buffer.BlockCopy(be, 0, r, 0, Math.Min(be.Length, len));
        return r;
    }

    // AES-128-GCM（tag 截 12 字节，与固件一致）
    static byte[] AesBlock(byte[] key, byte[] block)
    {
        using (var aes = new AesCryptoServiceProvider())
        {
            aes.Key = key; aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None;
            using (var enc = aes.CreateEncryptor()) return enc.TransformFinalBlock(block, 0, 16);
        }
    }
    static byte[] GHash(byte[] h, byte[] aad, byte[] ct)
    {
        byte[] y = new byte[16];
        Action<byte[]> absorb = delegate(byte[] data)
        {
            for (int off = 0; off < data.Length; off += 16)
            {
                for (int i = 0; i < 16; i++)
                    y[i] ^= (off + i < data.Length) ? data[off + i] : (byte)0;
                y = GfMul(y, h);
            }
        };
        absorb(aad); absorb(ct);
        var lens = new byte[16];
        WriteBe64(lens, 0, (ulong)aad.Length * 8);
        WriteBe64(lens, 8, (ulong)ct.Length * 8);
        for (int i = 0; i < 16; i++) y[i] ^= lens[i];
        return GfMul(y, h);
    }
    static void WriteBe64(byte[] b, int off, ulong v)
    {
        for (int i = 0; i < 8; i++) b[off + i] = (byte)(v >> (56 - 8 * i));
    }
    static byte[] GfMul(byte[] x, byte[] y)
    {
        // GF(2^128)，GCM 约定：位序反射，多项式 x^128+x^7+x^2+x+1
        var z = new byte[16];
        var v = (byte[])y.Clone();
        for (int i = 0; i < 128; i++)
        {
            if (((x[i >> 3] >> (7 - (i & 7))) & 1) == 1)
                for (int j = 0; j < 16; j++) z[j] ^= v[j];
            bool lsb = (v[15] & 1) == 1;
            for (int j = 15; j > 0; j--) v[j] = (byte)((v[j] >> 1) | ((v[j - 1] & 1) << 7));
            v[0] >>= 1;
            if (lsb) v[0] ^= 0xe1;
        }
        return z;
    }
    static byte[] GcmCrypt(byte[] key, byte[] nonce, byte[] data)
    {
        var outb = new byte[data.Length];
        var ctr = new byte[16];
        Buffer.BlockCopy(nonce, 0, ctr, 0, 12);
        for (int off = 0, block = 2; off < data.Length; off += 16, block++)
        {
            ctr[12] = (byte)(block >> 24); ctr[13] = (byte)(block >> 16);
            ctr[14] = (byte)(block >> 8); ctr[15] = (byte)block;
            byte[] ks = AesBlock(key, ctr);
            for (int i = 0; i < 16 && off + i < data.Length; i++) outb[off + i] = (byte)(data[off + i] ^ ks[i]);
        }
        return outb;
    }
    static byte[] FrameNonce(byte stream, uint ctr)
    {
        var n = new byte[12];
        n[0] = stream;
        n[8] = (byte)ctr; n[9] = (byte)(ctr >> 8); n[10] = (byte)(ctr >> 16); n[11] = (byte)(ctr >> 24);
        return n;
    }
    static byte[] Seal(byte[] key, byte type, byte stream, uint ctr, byte[] plain)
    {
        var hdr = new byte[] { type, (byte)ctr, (byte)(ctr >> 8), (byte)(ctr >> 16), (byte)(ctr >> 24) };
        byte[] nonce = FrameNonce(stream, ctr);
        byte[] ct = GcmCrypt(key, nonce, plain);
        byte[] h = AesBlock(key, new byte[16]);
        byte[] s = GHash(h, hdr, ct);
        var j0 = new byte[16]; Buffer.BlockCopy(nonce, 0, j0, 0, 12); j0[15] = 1;
        byte[] ej0 = AesBlock(key, j0);
        var tag = new byte[12];
        for (int i = 0; i < 12; i++) tag[i] = (byte)(s[i] ^ ej0[i]);
        return Concat(hdr, ct, tag);
    }
    static byte[] OpenFrame(byte[] key, byte stream, byte[] frame, out uint ctr)
    {
        if (frame.Length < 17) throw new Exception("帧太短");
        ctr = (uint)(frame[1] | (frame[2] << 8) | (frame[3] << 16) | (frame[4] << 24));
        var hdr = new byte[5]; Buffer.BlockCopy(frame, 0, hdr, 0, 5);
        int ctLen = frame.Length - 17;
        var ct = new byte[ctLen]; Buffer.BlockCopy(frame, 5, ct, 0, ctLen);
        var tag = new byte[12]; Buffer.BlockCopy(frame, 5 + ctLen, tag, 0, 12);
        byte[] nonce = FrameNonce(stream, ctr);
        byte[] h = AesBlock(key, new byte[16]);
        byte[] s = GHash(h, hdr, ct);
        var j0 = new byte[16]; Buffer.BlockCopy(nonce, 0, j0, 0, 12); j0[15] = 1;
        byte[] ej0 = AesBlock(key, j0);
        for (int i = 0; i < 12; i++)
            if (tag[i] != (byte)(s[i] ^ ej0[i])) throw new Exception("帧校验失败");
        return GcmCrypt(key, nonce, ct);
    }

    // 纯逻辑自测：X25519 RFC7748 向量 + 配对/会话/密封帧往返（模拟板子一侧）
    static bool Esp32CryptoSelfTest()
    {
        try
        {
            byte[] scalar = Unhex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
            byte[] basePoint = new byte[32]; basePoint[0] = 9;
            // RFC7748 Alice 私钥 -> 公钥
            if (Hex(X25519(scalar, basePoint)) !=
                "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a") return false;
            // 配对/会话/密封帧往返：两边同算一把钥匙，帧能开、篡改被拒
            byte[] cPriv = RandomBytes(32), bPriv = RandomBytes(32);
            byte[] cPub = X25519(cPriv, basePoint), bPub = X25519(bPriv, basePoint);
            byte[] k1 = Hkdf(Encoding.ASCII.GetBytes("esp32agent-pair-v1"),
                             X25519(cPriv, bPub), Concat(cPub, bPub), 32);
            byte[] k2 = Hkdf(Encoding.ASCII.GetBytes("esp32agent-pair-v1"),
                             X25519(bPriv, cPub), Concat(cPub, bPub), 32);
            if (!MacEq(k1, k2)) return false;
            byte[] okm = Hkdf(Concat(new byte[16], new byte[16]), k1,
                              Encoding.ASCII.GetBytes("esp32agent-session-v1"), 32);
            var c2b = new byte[16]; Buffer.BlockCopy(okm, 0, c2b, 0, 16);
            byte[] frame = Seal(c2b, 0x10, (byte)'C', 1,
                                Concat(new byte[] { (byte)'c' }, Encoding.ASCII.GetBytes("1 ping")));
            uint ctr;
            byte[] plain = OpenFrame(c2b, (byte)'C', frame, out ctr);
            if (ctr != 1 || Encoding.ASCII.GetString(plain) != "c1 ping") return false;
            frame[6] ^= 1;
            try { OpenFrame(c2b, (byte)'C', frame, out ctr); return false; }
            catch { }
            return true;
        }
        catch { return false; }
    }

    // ---------- 配对状态存取（AppDir，含共享密钥，别外发） ----------
    static Dictionary<string, string> Esp32LoadState()
    {
        var d = new Dictionary<string, string>();
        try
        {
            foreach (string line in File.ReadAllLines(Esp32StateFile))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) d[line.Substring(0, eq)] = line.Substring(eq + 1).Trim();
            }
        }
        catch { }
        return d;
    }
    static void Esp32SaveState(Dictionary<string, string> d)
    {
        var sb = new StringBuilder();
        foreach (var kv in d) sb.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
        File.WriteAllText(Esp32StateFile, sb.ToString());
    }

    // ---------- 多板子：扫描列表 / 选中配对 / 已配对记忆 ----------
    // 状态文件里每块已配对板子一条：board.<地址hex>.name/client_id/key/board_id，
    // selected=<地址hex> 是上次选中的。旧版单板记录（client_id/key/board_id）
    // 首次连接成功后自动绑定到那块板子名下，不用重新配对。
    class Esp32BoardInfo
    {
        public ulong Addr;
        public ulong CliAddr;
        public bool AddrIsCli;   // Addr 是否 CLI 身份（随机静态地址，连接要带地址类型）
        public string Name;
        public short Rssi;
        public bool Paired;
    }

    static string Esp32AddrKey(ulong addr) { return addr.ToString("x12"); }

    static bool Esp32IsPaired(Dictionary<string, string> state, ulong addr)
    {
        return state.ContainsKey("board." + Esp32AddrKey(addr) + ".key");
    }

    // 扫描附近所有 ESP32 Agent 板子，按信号强弱排。
    // 板子一个广播集轮换两个身份：CLI 身份（服务 ...0010、名 "CLI ESP32 Agent XXXX"）
    // 每秒只占 250ms，其余时间是 App 身份（服务 ...0000+HID、名 "ESP32 Agent XXXX"）；
    // 名字在 scan response 里。用 WinRT 硬件过滤只认 ...0010 很容易整轮扫不到，
    // 所以不设过滤、全扫描后手动匹配：服务 UUID 命中，或名字含 ESP32 Agent。
    // 同一块板子两个身份地址不同，按名字后缀合并，优先留 CLI 地址（配对走它）。
    static List<Esp32BoardInfo> Esp32ScanBoards(int timeoutMs)
    {
        // 先按地址收集：广播包带服务 UUID、scan response 带名字，WinRT 是两个
        // Received 事件，旧版按名字合并会把同一身份拆成两条（一条没名字显示
        // "ESP32 Agent"、一条带后缀），还会把 CLI 的 scan response 误记成 App 地址。
        var byAddr = new Dictionary<ulong, Esp32BoardInfo>();
        var cliSvc = new Dictionary<ulong, bool>();
        string scanErr = null;
        var watcher = new BluetoothLEAdvertisementWatcher();
        watcher.ScanningMode = BluetoothLEScanningMode.Active;
        watcher.Stopped += delegate(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
        {
            if (e.Error != BluetoothError.Success) scanErr = e.Error.ToString();
        };
        watcher.Received += delegate(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            bool isCli = false;
            foreach (Guid g in e.Advertisement.ServiceUuids)
            {
                if (g == Esp32Svc) isCli = true;
            }
            string name = e.Advertisement.LocalName ?? "";
            bool nameHit = name.IndexOf("ESP32 Agent", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!isCli && !nameHit) return;
            lock (byAddr)
            {
                Esp32BoardInfo info;
                if (!byAddr.TryGetValue(e.BluetoothAddress, out info))
                {
                    info = new Esp32BoardInfo();
                    info.Addr = e.BluetoothAddress;
                    info.Rssi = short.MinValue;
                    byAddr[e.BluetoothAddress] = info;
                }
                if (e.RawSignalStrengthInDBm >= info.Rssi) info.Rssi = e.RawSignalStrengthInDBm;
                if (name.Length > 0) info.Name = name;
                if (isCli) cliSvc[e.BluetoothAddress] = true;
            }
        };
        watcher.Start();
        try { Esp32SleepCancel(timeoutMs); }
        finally { try { watcher.Stop(); } catch { } }
        if (byAddr.Count == 0 && scanErr != null)
            throw new Exception("蓝牙扫描被系统停了（" + scanErr + "），确认电脑蓝牙开着");
        // 再按名字后缀合并同一块板子的两个身份，优先留 CLI 地址（配对走它）；
        // 名字以 "CLI " 开头或广播了 CLI 服务的都是 CLI 身份。
        var found = new Dictionary<string, Esp32BoardInfo>();
        lock (byAddr)
        {
            foreach (var raw in byAddr.Values)
            {
                string rawName = raw.Name ?? "";
                bool isCli = cliSvc.ContainsKey(raw.Addr) || rawName.StartsWith("CLI ");
                // 合并键用后缀（去掉 CLI 前缀），但显示名保留完整电脑入口名
                // "CLI ESP32 Agent XXXX"，不剥前缀，免得和手机入口同名搞混。
                string suffix = rawName.StartsWith("CLI ") ? rawName.Substring(4) : rawName;
                string display = suffix.Length > 0 ? "CLI " + suffix : "";
                string key = suffix.Length > 0 ? suffix : Esp32AddrKey(raw.Addr);
                Esp32BoardInfo info;
                if (!found.TryGetValue(key, out info))
                {
                    info = new Esp32BoardInfo();
                    info.Rssi = short.MinValue;
                    found[key] = info;
                }
                if (raw.Rssi >= info.Rssi) info.Rssi = raw.Rssi;
                if (display.Length > 0) info.Name = display;
                if (isCli) { info.Addr = raw.Addr; info.CliAddr = raw.Addr; info.AddrIsCli = true; }
                else if (info.Addr == 0) { info.Addr = raw.Addr; info.AddrIsCli = false; }
            }
        }
        var state = Esp32LoadState();
        var list = new List<Esp32BoardInfo>();
        foreach (var info in found.Values)
        {
            if (string.IsNullOrEmpty(info.Name)) info.Name = "CLI ESP32 Agent";
            info.Paired = Esp32IsPaired(state, info.Addr);
            list.Add(info);
        }
        list.Sort(delegate(Esp32BoardInfo a, Esp32BoardInfo b) { return b.Rssi.CompareTo(a.Rssi); });
        Log("esp32 scan: " + list.Count + " board(s)" +
            (list.Count > 0 ? " [" + string.Join(", ", list.ConvertAll(
                delegate(Esp32BoardInfo b) { return b.Name + " " + b.Rssi + "dBm" + (b.Paired ? " paired" : ""); }).ToArray()) + "]" : ""));
        return list;
    }

    static string Esp32ScanText()
    {
        // 扫描只是扫描，跟连接没有任何关系：已连接也照常扫描，
        // 不拆 GATT 会话、不触发重连、不改连接状态。
        bool connected = Esp32IsConnected();
        string connectedName = Esp32BoardName;
        var boards = Esp32ScanBoards(10000);
        var sb = new StringBuilder();
        bool connectedListed = false;
        foreach (var b in boards)
        {
            bool isConnected = connected && b.Name == connectedName;
            if (isConnected) connectedListed = true;
            sb.Append(b.Name).Append(" 信号 ").Append(b.Rssi).Append(" dBm")
              .Append(b.Paired ? " 已配对" : " 未配对")
              .Append(isConnected ? " 已连接" : "").Append("\r\n");
        }
        // 已连接板子不广播 CLI、扫不到时，仍保留它的已连接条目
        if (connected && !connectedListed && connectedName.Length > 0)
            sb.Append(connectedName).Append(" 已连接（连接中不广播，扫描未出现）\r\n");
        if (sb.Length == 0) return "没扫到板子（确认板子通电、电脑蓝牙开着）";
        return sb.ToString().TrimEnd();
    }

    static void Esp32DisconnectLocked()
    {
        Esp32OutChar = null; Esp32OutHandler = null;
        Esp32StatusLogTick = 0; Esp32StatusFramesSinceLog = 0;
        try { if (Esp32Session != null) Esp32Session.Dispose(); } catch { }
        try { if (Esp32Device != null) Esp32Device.Dispose(); } catch { }
        Esp32Device = null; Esp32Session = null; Esp32Mtu = 0; Esp32InChar = null; Esp32Inbox = null;
        Esp32LinkDown = false;
        Esp32C2b = Esp32B2c = null;
        Esp32StateText = "未连接";
    }

    // 只连 CLI 身份：扫到的若是 App 身份，先等它切到 CLI 广播拿到 CLI 地址再连。
    static ulong Esp32ResolveCliAddr(ulong addr, string name)
    {
        var boards = Esp32ScanBoards(12000);
        foreach (var b in boards)
        {
            if (b.CliAddr != 0 && (b.Addr == addr || b.CliAddr == addr ||
                (!string.IsNullOrEmpty(name) && b.Name == name)))
                return b.CliAddr;
        }
        if (boards.Count == 1 && boards[0].CliAddr != 0) return boards[0].CliAddr;
        return 0;
    }

    // WinRT 异步调用带超时等：不带超时一吃就是几十秒（Uncached GATT 查询实测），
    // 单次 connect 曾拖到 126 秒。超时抛异常走失败路径，尽快停下显示。
    static T Esp32Await<T>(Windows.Foundation.IAsyncOperation<T> op, int timeoutMs, string what)
    {
        var task = op.AsTask();
        // 分片等：取消连接时 200ms 内停下，不干等满超时。
        // 被放弃的 WinRT 操作在后台自行结束，结果无人接收、无副作用。
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(500, timeoutMs));
        while (true)
        {
            Esp32CheckCancel();
            int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) throw new Exception(what + "超时");
            bool done;
            try { done = task.Wait(Math.Min(200, left)); }
            catch (AggregateException ae)
            {
                if (ae.InnerException != null) throw ae.InnerException;
                throw;
            }
            if (done) return task.Result;
        }
    }

    // maxAttempts/deadlineMs 由调用方定：自动重连每轮只做 1 次 GATT 尝试
    // （3 轮自动重连合计最多 3 次，不和内部重试叠乘），单轮上限 15 秒；
    // 手动连接最多 3 次 GATT 尝试、总上限 30 秒。
    static ulong Esp32ConnectToLocked(ulong addr, string name, bool addrIsCli, int maxAttempts, int deadlineMs)
    {
        Esp32DisconnectLocked();
        Esp32BoardName = name ?? "";
        string lastErr = "蓝牙连接失败";
        var sw = Stopwatch.StartNew();
        int attempt = 0;
        for (; attempt < maxAttempts; attempt++)
        {
            int Left() { return (int)(deadlineMs - sw.ElapsedMilliseconds); }
            if (Left() <= 1000) { lastErr = "蓝牙连接超时"; break; }
            try
            {
                // CLI 身份是随机静态地址、App 身份是公开地址：不带地址类型时
                // Windows 对随机地址常常连不上，GATT 查询直接报 Unreachable。
                var dev = Esp32Await(BluetoothLEDevice.FromBluetoothAddressAsync(addr,
                    addrIsCli ? BluetoothAddressType.Random : BluetoothAddressType.Public),
                    Math.Min(4000, Left()), "蓝牙连接");
                if (dev == null) throw new Exception("蓝牙连接失败");
                // 维持 GATT 会话并等 MTU 协商：配对回复 55 字节，默认 MTU 23 时
                // 板子发不出通知会静默丢弃，电脑只看到等回复超时。
                var session = Esp32Await(GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId),
                    Math.Min(4000, Left()), "蓝牙会话");
                session.MaintainConnection = true;
                for (int i = 0; i < 30 && dev.ConnectionStatus != BluetoothConnectionStatus.Connected; i++)
                    Esp32SleepCancel(100);
                for (int i = 0; i < 20 && dev.ConnectionStatus == BluetoothConnectionStatus.Connected
                     && session.MaxPduSize < 64; i++) Esp32SleepCancel(100);
                Esp32Mtu = session.MaxPduSize;
                Log("esp32 gatt mtu=" + Esp32Mtu + " status=" + dev.ConnectionStatus);
                // 特征查询先走缓存：刚断开就 Uncached 查询常吃 AccessDenied，
                // 一吃就是几十秒；缓存没有再 Uncached 兜底（都带超时、受总上限约束）。
                var svcRes = Esp32Await(dev.GetGattServicesForUuidAsync(Esp32Svc, BluetoothCacheMode.Cached),
                    Math.Min(3000, Left()), "查板子服务");
                if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0)
                    svcRes = Esp32Await(dev.GetGattServicesForUuidAsync(Esp32Svc, BluetoothCacheMode.Uncached),
                        Math.Min(5000, Left()), "查板子服务");
                if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0)
                    throw new Exception("板子没有 CLI 服务（" + svcRes.Status + "）");
                var svc = svcRes.Services[0];
                var inRes = Esp32Await(svc.GetCharacteristicsForUuidAsync(Esp32In, BluetoothCacheMode.Cached),
                    Math.Min(3000, Left()), "查板子特征");
                if (inRes.Status != GattCommunicationStatus.Success || inRes.Characteristics.Count == 0)
                    inRes = Esp32Await(svc.GetCharacteristicsForUuidAsync(Esp32In, BluetoothCacheMode.Uncached),
                        Math.Min(5000, Left()), "查板子特征");
                var outRes = Esp32Await(svc.GetCharacteristicsForUuidAsync(Esp32Out, BluetoothCacheMode.Cached),
                    Math.Min(3000, Left()), "查板子特征");
                if (outRes.Status != GattCommunicationStatus.Success || outRes.Characteristics.Count == 0)
                    outRes = Esp32Await(svc.GetCharacteristicsForUuidAsync(Esp32Out, BluetoothCacheMode.Uncached),
                        Math.Min(5000, Left()), "查板子特征");
                if (inRes.Status != GattCommunicationStatus.Success ||
                    outRes.Status != GattCommunicationStatus.Success ||
                    inRes.Characteristics.Count == 0 || outRes.Characteristics.Count == 0)
                    throw new Exception("板子 CLI 特征不全（" + inRes.Status + "/" + outRes.Status + "）");
                var inbox = new BlockingCollection<byte[]>();
                Esp32Inbox = inbox;
                var outChar = outRes.Characteristics[0];
                Esp32OutChar = outChar;  // 常驻引用，别让通知特征随局部变量被 GC
                Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> outHandler =
                    delegate(GattCharacteristic sender, GattValueChangedEventArgs e)
                {
                    byte[] b;
                    CryptographicBuffer.CopyToByteArray(e.CharacteristicValue, out b);
                    try
                    {
                        // 通知回调就地消费状态帧：更新 Esp32LastStatus 后丢弃，不再堆进 Esp32Inbox（空闲时只增不减）；
                        // 指令回复等其它帧返回明文 payload 交给等待者。
                        byte[] payload = Esp32ConsumeNotifyFrame(b);
                        if (payload != null) inbox.Add(payload);  // 只进本次会话的队列，旧连接通知不串入
                    }
                    catch (Exception ex) { Log("esp32 rx frame error: " + ex.Message); }
                };
                Esp32OutHandler = outHandler;
                outChar.ValueChanged += outHandler;
                var cccd = Esp32Await(outChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify),
                    Math.Min(4000, Left()), "订阅板子通知");
                if (cccd != GattCommunicationStatus.Success)
                    throw new Exception("订阅板子通知失败（" + cccd + "）");
                Esp32Device = dev;
                Esp32LinkDown = false;
                dev.ConnectionStatusChanged += delegate(BluetoothLEDevice sender, object args)
                {
                    if (sender.ConnectionStatus != BluetoothConnectionStatus.Connected &&
                        object.ReferenceEquals(sender, Esp32Device))
                    {
                        Esp32LinkDown = true;
                        if (!Esp32ManualDisconnect)
                            Esp32StateText = Esp32AutoReconnectAttempts >= Esp32AutoReconnectMax
                                ? "重连失败" : "重连中";
                        Log("esp32 gatt link down: " + sender.ConnectionStatus);
                    }
                };
                Esp32Session = session;
                Esp32InChar = inRes.Characteristics[0];
                return addr;
            }
            catch (Exception ex)
            {
                if (Esp32IsCancel(ex)) { Esp32DisconnectLocked(); throw; }
                lastErr = ex.Message;
                Esp32DisconnectLocked();
                Esp32BoardName = name ?? "";
                if (attempt >= maxAttempts - 1) break;
                if (addrIsCli)
                {
                    // CLI 地址已知就别扫描找地址（一次 12 秒，还扫不到已连接的板子）；
                    // 等 Windows 把旧 GATT 会话收干净再重试。
                    Esp32SleepCancel(1000);
                }
                else
                {
                    ulong cli = Esp32ResolveCliAddr(addr, name);
                    if (cli != 0 && cli != addr) { addr = cli; addrIsCli = true; }
                    else if (cli != 0) addrIsCli = true;
                    else Esp32SleepCancel(1000);
                }
            }
        }
        throw new Exception(lastErr + "（尝试 " + Math.Min(attempt + 1, maxAttempts) + " 次，耗时 " +
            (sw.ElapsedMilliseconds / 1000) + " 秒；确认板子屏幕「配对电脑」窗开着、离电脑近一点）");
    }

    static void Esp32WriteLocked(byte[] frame)
    {
        Log("esp32 tx frame type=0x" + (frame.Length > 0 ? frame[0].ToString("x2") : "--") +
            " len=" + frame.Length + " mtu=" + Esp32Mtu);
        var st = Esp32Await(Esp32InChar.WriteValueAsync(
            CryptographicBuffer.CreateFromByteArray(frame),
            GattWriteOption.WriteWithResponse), 5000, "蓝牙写入");
        if (st != GattCommunicationStatus.Success)
            throw new Exception("蓝牙写入失败（" + st + "）");
    }

    // 通知回调（后台线程）里就地处理一帧：
    //   0x10 数据帧且会话密钥已就绪 → 解密、校验帧序号；
    //     's' 状态帧：更新 Esp32LastStatus 后丢掉，不进 Esp32Inbox；
    //     其它（'r' 回复）→ 返回明文 payload 给等待中的指令；
    //   其余帧（hello/pair 的 0x82/0x81、0xE0 错误）原样返回，交给等待者按原逻辑处理。
    static byte[] Esp32ConsumeNotifyFrame(byte[] b)
    {
        if (b == null || b.Length == 0) return b;
        if (b[0] != 0x10 || Esp32B2c == null)
        {
            Log("esp32 rx frame type=0x" + b[0].ToString("x2") + " len=" + b.Length);
            return b;
        }
        uint ctr;
        byte[] p = OpenFrame(Esp32B2c, (byte)'B', b, out ctr);
        if (ctr != Esp32RxCtr + 1)
        {
            // 帧序号断了：不改 Esp32RxCtr，原样交给等待者，由它按原逻辑断开重连
            Log("esp32 rx frame seq gap: got " + ctr + " want " + (Esp32RxCtr + 1) + " len=" + b.Length);
            return b;
        }
        Esp32RxCtr = ctr;
        if (p.Length > 0 && p[0] == (byte)'s')
        {
            Esp32LastStatus = Encoding.UTF8.GetString(p, 1, p.Length - 1);
            Esp32LogStatusFrame(b.Length);
            return null;
        }
        Log("esp32 rx frame type=0x10 len=" + b.Length);
        return p;
    }

    // 状态帧日志限速：1Hz 状态帧最多每 60 秒记一行（带这段时间的帧数），别把日志和界面刷屏
    static void Esp32LogStatusFrame(int len)
    {
        int n = Interlocked.Increment(ref Esp32StatusFramesSinceLog);
        long now = DateTime.UtcNow.Ticks;
        if (Esp32StatusLogTick == 0 || now - Esp32StatusLogTick >= TimeSpan.TicksPerMinute)
        {
            Esp32StatusLogTick = now;
            Interlocked.Exchange(ref Esp32StatusFramesSinceLog, 0);
            Log("esp32 rx frame type=0x10 len=" + len + " (status x" + n + "/60s)");
        }
    }

    static byte[] Esp32WaitPlainLocked(byte wantType, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) throw new Exception("等板子回复超时");
            Esp32CheckCancel();
            byte[] frame;
            if (!Esp32Inbox.TryTake(out frame, Math.Min(200, left))) continue;
            if (frame.Length > 0 && frame[0] == 0xE0)
            {
                string why = Encoding.ASCII.GetString(frame, 1, frame.Length - 1);
                if (why.IndexOf("pairing window closed") >= 0)
                    throw new Exception("板子配对窗没开：先点板子屏幕「配对电脑」，看到倒计时再点连接");
                throw new Exception("板子拒绝：" + why);
            }
            if (frame.Length > 0 && frame[0] == wantType)
            {
                var body = new byte[frame.Length - 1];
                Buffer.BlockCopy(frame, 1, body, 0, body.Length);
                return body;
            }
        }
    }

    // 与选中板子配对（需板子配对窗开着），结果按板子地址记下来
    static void Esp32PairLocked(ulong addr, string name)
    {
        var state = Esp32LoadState();
        string prefix = "board." + Esp32AddrKey(addr) + ".";
        byte[] cid = state.ContainsKey(prefix + "client_id") ? Unhex(state[prefix + "client_id"]) : RandomBytes(16);
        byte[] priv = RandomBytes(32);
        var basePoint = new byte[32]; basePoint[0] = 9;
        byte[] cPub = X25519(priv, basePoint);
        Esp32WriteLocked(Concat(new byte[] { 0x01 }, cPub, cid));
        byte[] body = Esp32WaitPlainLocked(0x81, 5000);
        if (body.Length != 54) throw new Exception("配对回复长度不对");
        var bPub = new byte[32]; Buffer.BlockCopy(body, 0, bPub, 0, 32);
        var boardId = new byte[6]; Buffer.BlockCopy(body, 32, boardId, 0, 6);
        var mac = new byte[16]; Buffer.BlockCopy(body, 38, mac, 0, 16);
        byte[] shared = X25519(priv, bPub);
        byte[] key = Hkdf(Encoding.ASCII.GetBytes("esp32agent-pair-v1"), shared,
                           Concat(cPub, bPub), 32);
        if (!MacEq(mac, CliMac(key, "paired", cid))) throw new Exception("配对校验失败");
        state[prefix + "client_id"] = Hex(cid);
        state[prefix + "key"] = Hex(key);
        state[prefix + "board_id"] = Hex(boardId);
        state[prefix + "name"] = name ?? "";
        state["selected"] = Esp32AddrKey(addr);
        Esp32SaveState(state);
    }

    static void Esp32HelloLocked(byte[] cid, byte[] key)
    {
        byte[] cNonce = RandomBytes(16);
        Esp32WriteLocked(Concat(new byte[] { 0x02 }, cid, cNonce));
        byte[] body = Esp32WaitPlainLocked(0x82, 4000);
        if (body.Length != 38) throw new Exception("会话回复长度不对");
        var bNonce = new byte[16]; Buffer.BlockCopy(body, 0, bNonce, 0, 16);
        var mac = new byte[16]; Buffer.BlockCopy(body, 22, mac, 0, 16);
        if (!MacEq(mac, CliMac(key, "hello", cNonce, bNonce))) throw new Exception("会话校验失败");
        byte[] okm = Hkdf(Concat(cNonce, bNonce), key,
                          Encoding.ASCII.GetBytes("esp32agent-session-v1"), 32);
        Esp32C2b = new byte[16]; Buffer.BlockCopy(okm, 0, Esp32C2b, 0, 16);
        Esp32B2c = new byte[16]; Buffer.BlockCopy(okm, 16, Esp32B2c, 0, 16);
        Esp32TxCtr = 0; Esp32RxCtr = 0;
        Esp32StateText = "已连接";
    }

    // 用已记住的配对与选中板子建会话；旧版单板记录也试一次，成功就绑定到这块板子
    static void Esp32HelloRememberedLocked(ulong addr, string name)
    {
        var state = Esp32LoadState();
        string prefix = "board." + Esp32AddrKey(addr) + ".";
        if (state.ContainsKey(prefix + "client_id") && state.ContainsKey(prefix + "key"))
        {
            Esp32HelloLocked(Unhex(state[prefix + "client_id"]), Unhex(state[prefix + "key"]));
            if (!string.IsNullOrEmpty(name)) state[prefix + "name"] = name;
            state["selected"] = Esp32AddrKey(addr);
            Esp32SaveState(state);
            return;
        }
        if (state.ContainsKey("client_id") && state.ContainsKey("key"))
        {
            Esp32HelloLocked(Unhex(state["client_id"]), Unhex(state["key"]));
            state[prefix + "client_id"] = state["client_id"];
            state[prefix + "key"] = state["key"];
            if (state.ContainsKey("board_id")) state[prefix + "board_id"] = state["board_id"];
            state[prefix + "name"] = name ?? "";
            state["selected"] = Esp32AddrKey(addr);
            state.Remove("client_id"); state.Remove("key"); state.Remove("board_id");
            Esp32SaveState(state);
            return;
        }
        throw new Exception("这台电脑还没和板子配对：先点板子屏幕「配对电脑」开窗，再点「连接选中板子」");
    }

    // 连接后板子会推一帧状态（与回复共用帧序号）：排空它再报已连接，
    // 免得状态帧和下一条指令的回复在队列里交错。
    static void Esp32DrainInboxLocked(int ms)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        while (true)
        {
            int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) return;
            byte[] frame;
            if (!Esp32Inbox.TryTake(out frame, left)) return;
            if (frame.Length == 0) continue;
            if (frame[0] == 0x10 && Esp32B2c != null)
            {
                try
                {
                    uint ctr;
                    byte[] p = OpenFrame(Esp32B2c, (byte)'B', frame, out ctr);
                    if (ctr == Esp32RxCtr + 1)
                    {
                        Esp32RxCtr = ctr;
                        if (p.Length > 0 && p[0] == (byte)'s')
                            Esp32LastStatus = Encoding.UTF8.GetString(p, 1, p.Length - 1);
                    }
                }
                catch { }
                continue;
            }
            // 通知回调已解密的明文 payload：状态帧也认一下；其它（'r' 回复）放回队列留给等待者
            if (frame[0] == (byte)'s') { Esp32LastStatus = Encoding.UTF8.GetString(frame, 1, frame.Length - 1); continue; }
            Esp32Inbox.Add(frame);
            return;
        }
    }

    static string Esp32FinishConnectLocked()
    {
        // 连接/重连成功自动 ping 一次确认链路
        string reply = Esp32CmdLocked("ping", 4000);
        Esp32LastPingOkAt = DateTime.UtcNow;
        Esp32LastPingReply = reply;
        Esp32DrainInboxLocked(300);
        Esp32StateText = "已连接";
        Esp32LastResult = "已连接 " + Esp32BoardName + "，ping -> " + reply;
        return reply;
    }

    static bool Esp32HasRecord(ulong addr)
    {
        var state = Esp32LoadState();
        string prefix = "board." + Esp32AddrKey(addr) + ".";
        return (state.ContainsKey(prefix + "client_id") && state.ContainsKey(prefix + "key")) ||
               (state.ContainsKey("client_id") && state.ContainsKey("key"));
    }

    // 配对连接用户选中的那块
    static string Esp32PairAndConnectBoard(Esp32BoardInfo b) { return Esp32PairAndConnectBoard(b.Addr, b.Name, b.AddrIsCli); }
    static string Esp32PairAndConnectBoard(ulong addr, string name) { return Esp32PairAndConnectBoard(addr, name, true); }
    static string Esp32PairAndConnectBoard(ulong addr, string name, bool addrIsCli)
    {
        Esp32BeginOp();
        try
        {
            Esp32WaitConnectGate("指令配对连接", 25000);
            try
            {
                Esp32CheckCancel();
                Esp32ManualDisconnect = false;
                Esp32AutoReconnectAttempts = 0;
                lock (Esp32Lock)
                {
                    try
                    {
                        Log("esp32 pair-connect start: " + name);
                        Esp32StateText = "连接中";
                        addr = Esp32ConnectToLocked(addr, name, addrIsCli, 2, 15000);
                        Log("esp32 gatt connected, sending pair frame: " + name);
                        Esp32PairLocked(addr, name);
                        Esp32HelloRememberedLocked(addr, name);
                        string ok = "配对连接成功（" + name + "，ping -> " + Esp32FinishConnectLocked() + "）";
                        Log("esp32 pair-connect ok: " + name);
                        return ok;
                    }
                    catch (Exception ex)
                    {
                        Log("esp32 pair-connect failed: " + name + " - " + ex.Message);
                        Esp32DisconnectLocked();
                        if (Esp32IsCancel(ex)) Esp32StateText = "已取消";
                        else
                        {
                            Esp32StateText = "连接失败：" + ex.Message;
                            Esp32LastConnectFailAt = DateTime.UtcNow;
                        }
                        throw;
                    }
                }
            }
            finally { Esp32EndConnect(); }
        }
        finally { Esp32EndOp(); }
    }

    // 连接用户选中的那块（已配对的直接连）。owner: manual=界面手动，
    // auto=自动重连，command=指令通道。手动才清手动断开标志并重置重连计数，
    // 且在真正拿到连接门之后才清，排队等待时被取消不会把取消冲掉。
    static string Esp32ConnectBoard(Esp32BoardInfo b) { return Esp32ConnectBoard(b.Addr, b.Name, b.AddrIsCli); }
    static string Esp32ConnectBoard(ulong addr, string name) { return Esp32ConnectBoard(addr, name, true); }
    static string Esp32ConnectBoard(ulong addr, string name, bool addrIsCli)
    {
        return Esp32ConnectBoardCore(addr, name, addrIsCli, "manual");
    }
    static string Esp32ConnectBoardCmd(ulong addr, string name, bool addrIsCli)
    {
        return Esp32ConnectBoardCore(addr, name, addrIsCli, "command");
    }

    static string Esp32ConnectBoardCore(ulong addr, string name, bool addrIsCli, string owner)
    {
        Esp32BeginOp();
        try
        {
            // 自动重连撞上已有连接直接让路，不排队、不计数（调用方已预检，
            // 这里再兜底竞态）。
            if (owner == "auto" && !Esp32TryBeginConnect("自动重连"))
                throw new OperationCanceledException("已取消连接");
            if (owner != "auto")
                Esp32WaitConnectGate(owner == "manual" ? "手动连接" : "指令连接", 25000);
            try
            {
                Esp32CheckCancel();
                if (owner == "manual")
                {
                    Esp32ManualDisconnect = false;
                    Esp32AutoReconnectAttempts = 0;  // 手动连接：自动重连重新计数
                }
                if (owner == "auto" && Esp32ManualDisconnect)
                    throw new OperationCanceledException("已取消连接");
                // 等门期间别人已经连上了：直接用，不再拆会话重连一轮。
                if (Esp32IsConnected() &&
                    (string.IsNullOrEmpty(name) || name == Esp32BoardName))
                {
                    Esp32StateText = "已连接";
                    return "已连接（" + Esp32BoardName + "，ping -> " + Esp32LastPingReply + "）";
                }
                lock (Esp32Lock)
                {
                    // 已经连着这块板子就别拆会话重连（拆重连正是 ping 超时级联的源头之一）：
                    // ping 验证通就直接报已连接，不通才走完整重连。
                    if (Esp32C2b != null && !Esp32LinkDown && Esp32Device != null &&
                        Esp32Device.ConnectionStatus == BluetoothConnectionStatus.Connected &&
                        (string.IsNullOrEmpty(name) || name == Esp32BoardName))
                    {
                        // 2 秒内刚 ping 通就别再 ping（只去自动重连线程与指令重连竞态的重复验证；
                        // 原 15 秒缓存会让已死的会话报假已连接，下一条指令直接吃超时）
                        if ((DateTime.UtcNow - Esp32LastPingOkAt).TotalSeconds < 2)
                        {
                            Esp32StateText = "已连接";
                            return "已连接（" + Esp32BoardName + "，ping -> " + Esp32LastPingReply + "）";
                        }
                        try
                        {
                            string r = Esp32CmdLocked("ping", 3000);
                            Esp32LastPingOkAt = DateTime.UtcNow;
                            Esp32LastPingReply = r;
                            Esp32StateText = "已连接";
                            return "已连接（" + Esp32BoardName + "，ping -> " + r + "）";
                        }
                        catch (Exception ex)
                        {
                            if (Esp32IsCancel(ex)) { Esp32DisconnectLocked(); Esp32StateText = "已取消"; throw; }
                            Log("esp32 connect: existing session ping failed (" + ex.Message + "), reconnecting");
                            Esp32DisconnectLocked();
                        }
                    }
                    try
                    {
                        Log("esp32 connect start: " + name + " (" + owner + ")");
                        Esp32StateText = "连接中";
                        // 总时长有界：手动 3 次尝试/18 秒，指令 2 次/15 秒，
                        // 自动每轮 1 次/12 秒（3 轮合计最多 3 次，不叠乘）。
                        addr = owner == "manual"
                            ? Esp32ConnectToLocked(addr, name, addrIsCli, 3, 18000)
                            : owner == "command"
                                ? Esp32ConnectToLocked(addr, name, addrIsCli, 2, 15000)
                                : Esp32ConnectToLocked(addr, name, addrIsCli, 1, 12000);
                        if (!Esp32HasRecord(addr))
                        {
                            // 一个「连接」按钮：没记录自动配对（板子需开「配对电脑」窗）。
                            Log("esp32 connect: no local record, auto-pairing: " + name);
                            Esp32PairLocked(addr, name);
                            Esp32HelloRememberedLocked(addr, name);
                        }
                        else
                        {
                            try { Esp32HelloRememberedLocked(addr, name); }
                            catch (Exception helloEx)
                            {
                                // 只有板子明确回 not paired 才算旧记录失效、自动重新配对；
                                // 单纯超时/校验失败是链路问题，重配对只会白拖一轮（窗没开
                                // 必然被拒），直接抛出去走重连。
                                if (helloEx.Message.IndexOf("not paired", StringComparison.OrdinalIgnoreCase) < 0)
                                    throw;
                                Log("esp32 connect: stale record (" + helloEx.Message + "), re-pairing: " + name);
                                Esp32PairLocked(addr, name);
                                Esp32HelloRememberedLocked(addr, name);
                            }
                        }
                        string ok = "连接成功（" + name + "，ping -> " + Esp32FinishConnectLocked() + "）";
                        Log("esp32 connect ok: " + name);
                        return ok;
                    }
                    catch (Exception ex)
                    {
                        Log("esp32 connect failed: " + name + " - " + ex.Message);
                        Esp32DisconnectLocked();
                        if (Esp32IsCancel(ex)) Esp32StateText = "已取消";
                        else
                        {
                            Esp32StateText = "连接失败：" + ex.Message;
                            Esp32LastConnectFailAt = DateTime.UtcNow;
                        }
                        throw;
                    }
                }
            }
            finally { Esp32EndConnect(); }
        }
        finally { Esp32EndOp(); }
    }

    // 忘记这块板子：删本地配对记录并断开，下次连接自动重新配对。
    static string Esp32ForgetBoard(Esp32BoardInfo b)
    {
        Esp32ManualDisconnect = true;
        Interlocked.Increment(ref Esp32OpGen);  // 先取消在跑的连接，锁尽快释放
        lock (Esp32Lock)
        {
            Esp32DisconnectLocked();
            var state = Esp32LoadState();
            string prefix = "board." + Esp32AddrKey(b.Addr) + ".";
            var keys = new List<string>();
            foreach (var k in state.Keys) if (k.StartsWith(prefix)) keys.Add(k);
            foreach (var k in keys) state.Remove(k);
            state.Remove("client_id"); state.Remove("key"); state.Remove("board_id");
            string sel;
            if (state.TryGetValue("selected", out sel) && sel == Esp32AddrKey(b.Addr))
                state.Remove("selected");
            Esp32SaveState(state);
            Esp32StateText = "未连接";
            Log("esp32 forget: " + b.Name);
            return "已清除 " + b.Name + " 的配对记录，下次连接自动重新配对";
        }
    }

    // 按名字片段找板子（指令通道 esp32 pair/connect <片段>）
    static Esp32BoardInfo Esp32FindBoard(string namePart)
    {
        var boards = Esp32ScanBoards(10000);
        if (boards.Count == 0) throw new Exception("没扫到板子（确认板子通电、电脑蓝牙开着）");
        if (string.IsNullOrEmpty(namePart))
        {
            if (boards.Count > 1)
            {
                var names = new List<string>();
                foreach (var b in boards) names.Add(b.Name);
                throw new Exception("扫到多块板子（" + string.Join("、", names.ToArray()) +
                    "），在小助手「ESP32 板子」页选中一块再配对，或用 esp32 pair <名字片段>");
            }
            return boards[0];
        }
        foreach (var b in boards)
            if (b.Name.IndexOf(namePart, StringComparison.OrdinalIgnoreCase) >= 0) return b;
        throw new Exception("没扫到名字含 " + namePart + " 的板子");
    }

    static string Esp32PairAndConnect() { return Esp32PairAndConnect(""); }
    static string Esp32PairAndConnect(string namePart)
    {
        var b = Esp32FindBoard(namePart);
        return Esp32PairAndConnectBoard(b);
    }

    // 自动重连专用：不清除手动断开标志，连接前再查一次，防和手动断开竞态
    static string Esp32ConnectAuto()
    {
        if (Esp32ManualDisconnect) throw new Exception("已手动断开");
        var state = Esp32LoadState();
        string sel;
        if (!state.TryGetValue("selected", out sel) ||
            !state.ContainsKey("board." + sel + ".key"))
            throw new Exception("还没有上次选中的板子");
        ulong addr = Convert.ToUInt64(sel, 16);
        string name;
        state.TryGetValue("board." + sel + ".name", out name);
        if (Esp32ManualDisconnect) throw new Exception("已手动断开");
        return Esp32ConnectBoardCore(addr, name ?? "", true, "auto");
    }

    // 用已保存的配对直接连接：优先上次选中的那块
    static string Esp32Connect() { return Esp32Connect(""); }
    static string Esp32Connect(string namePart)
    {
        if (Esp32IsConnected() && string.IsNullOrEmpty(namePart))
            return "已连接";
        if (!string.IsNullOrEmpty(namePart))
        {
            var b = Esp32FindBoard(namePart);
            return Esp32ConnectBoardCmd(b.Addr, b.Name, b.AddrIsCli);
        }
        var state = Esp32LoadState();
        string sel;
        if (state.TryGetValue("selected", out sel) &&
            state.ContainsKey("board." + sel + ".key"))
        {
            ulong addr = Convert.ToUInt64(sel, 16);
            string name;
            state.TryGetValue("board." + sel + ".name", out name);
            return Esp32ConnectBoardCmd(addr, name ?? "", true);
        }
        // 还没选过：扫一遍，只有一块就连它，多块让用户选
        var board = Esp32FindBoard("");
        return Esp32ConnectBoardCmd(board.Addr, board.Name, board.AddrIsCli);
    }

    static string Esp32CmdLocked(string command, int timeoutMs)
    {
        if (Esp32C2b == null) throw new Exception("板子未连接");
        int id = Esp32NextId++;
        Esp32TxCtr++;
        byte[] plain = Concat(new byte[] { (byte)'c' },
                              Encoding.UTF8.GetBytes(id + " " + command));
        Esp32WriteLocked(Seal(Esp32C2b, 0x10, (byte)'C', Esp32TxCtr, plain));
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) throw new Exception("等板子回复超时：" + command);
            Esp32CheckCancel();
            byte[] frame;
            if (!Esp32Inbox.TryTake(out frame, Math.Min(200, left))) continue;
            if (frame.Length > 0 && frame[0] == 0xE0)
                throw new Exception("板子拒绝：" + Encoding.ASCII.GetString(frame, 1, frame.Length - 1));
            if (frame.Length == 0) continue;
            byte[] p;
            if (frame[0] == 0x10)
            {
                // 老路径：会话密钥就绪前到达的数据帧（通知回调没解密），按原逻辑解密并校验帧序号
                uint ctr;
                p = OpenFrame(Esp32B2c, (byte)'B', frame, out ctr);
                if (ctr != Esp32RxCtr + 1)
                {
                    Esp32DisconnectLocked();
                    throw new Exception("板子帧序号断了，已断开，请重新连接");
                }
                Esp32RxCtr = ctr;
            }
            else p = frame;  // 通知回调已解密、验过序号的明文 payload（'r' 回复等）
            if (p.Length == 0) continue;
            string text = Encoding.UTF8.GetString(p, 1, p.Length - 1);
            if (p[0] == (byte)'s') { Esp32LastStatus = text; continue; }
            if (p[0] == (byte)'r')
            {
                int sp = text.IndexOf(' ');
                int rid = sp > 0 ? int.Parse(text.Substring(0, sp)) : -1;
                if (rid == id) return sp > 0 ? text.Substring(sp + 1) : "";
            }
        }
    }

    // 指令通道入口：esp32 <命令>，没连上先自动连上次选中的板子。
    // 单次超时 6 秒（不再干等 20 秒）；回复超时自动重建会话重试一次；
    // 失败后状态如实显示重连中，自动重连线程接手。
    static string Esp32Command(string command) { return Esp32Command(command, null); }

    static string Esp32Command(string command, Action<string> progress)
    {
        System.Threading.Interlocked.Exchange(ref Esp32LastCmdTick, Environment.TickCount);
        Esp32BeginOp();
        try { return Esp32CommandInner(command, progress); }
        finally { Esp32EndOp(); }
    }

    static string Esp32CommandInner(string command, Action<string> progress)
    {
        var sw = Stopwatch.StartNew();
        bool isPing = command.Trim() == "ping";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!Esp32IsConnected())
            {
                if (attempt > 0 && progress != null) progress("指令超时，正在重建连接重试…");
                string connectResult = Esp32Connect();
                // 连接/重连成功时 FinishConnect 已自动 ping 一次：
                // 本条指令本身就是 ping 时直接用那次结果，不再连 ping 第二次。
                if (isPing && connectResult != null)
                {
                    int pi = connectResult.IndexOf("ping -> ");
                    if (pi >= 0)
                    {
                        string reply = connectResult.Substring(pi + 8).TrimEnd('）', ')', ' ');
                        Esp32LastPingOkAt = DateTime.UtcNow;
                        Esp32LastPingReply = reply;
                        return reply;
                    }
                }
            }
            try
            {
                lock (Esp32Lock) return Esp32CmdLocked(command, 6000);
            }
            catch (Exception ex)
            {
                if (Esp32IsCancel(ex)) throw;
                lock (Esp32Lock)
                {
                    Esp32DisconnectLocked();
                    Esp32StateText = Esp32ManualDisconnect ? "已手动断开" : "重连中";
                }
                Log("esp32 cmd failed attempt " + (attempt + 1) + ": " + command + " - " + ex.Message);
                // 回复超时（含非 ping）重建会话重试一次：会话假死时第一条指令
                // 必然吃超时，不重试就等于每条指令都要用户手动再发。明确拒绝/
                // 帧错误不重试。注意 move/click 若已执行只是回复丢了，重发会
                // 多动一次——校准/控制都靠截图验证落点，可接受。
                bool timeout = ex.Message.IndexOf("等板子回复超时") >= 0;
                // 总时长有界：已经耗掉 15 秒就不再重建重试堵批次队列，
                // 如实报失败，自动重连（5 秒后）接手。
                if (!timeout || attempt == 1 || sw.ElapsedMilliseconds > 15000)
                    throw new Exception(ex.Message + "（耗时 " + sw.ElapsedMilliseconds + "ms" +
                        (attempt == 1 ? "，已重建连接重试一次仍失败" : "") + "）");
            }
        }
        throw new Exception("等板子回复超时：" + command);
    }

    // 界面测试 ping：显示耗时，重试过程有进度文案
    static string Esp32Ping(Action<string> progress)
    {
        var sw = Stopwatch.StartNew();
        string r = Esp32Command("ping", progress);
        return r + "（耗时 " + sw.ElapsedMilliseconds + "ms）";
    }

    // 手动断开：停自动重连，直到再点连接
    static void Esp32Disconnect()
    {
        if (Esp32IsConnecting()) { Esp32CancelConnect(); return; }
        Esp32ManualDisconnect = true;
        lock (Esp32Lock)
        {
            Esp32DisconnectLocked();
            Esp32StateText = "已手动断开";
        }
        Esp32LastResult = "已手动断开，自动重连已停；点「连接选中板子」恢复";
    }
}
