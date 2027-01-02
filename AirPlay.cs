using System;
using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// 投屏（AirPlay 接收）组件管理：UxPlay 单独下载，不打包进小助手 exe，
// 约定放在 %LOCALAPPDATA%\MuseHelper\uxplay\uxplay.exe（连同其 DLL 一起）。
// 小助手只负责检测、引导安装、启动/停止和状态显示，保持 exe 小体积。
partial class MuseHelper
{
    static string UxPlayDir { get { return Path.Combine(AppDir, "uxplay"); } }
    static string UxPlayExe { get { return Path.Combine(UxPlayDir, "uxplay.exe"); } }
    static string UxPlayVersionFile { get { return Path.Combine(UxPlayDir, "uxplay-version.txt"); } }
    const string UxPlayDownloadUrl = "https://github.com/mobaiit/muse-helper/releases/download/v1.3.8/uxplay-win64.zip";
    const string UxPlayComponentVersion = "1.74";
    const string AirPlayName = "MuseHelper-AirPlay";

    static bool UxPlayInstalled()
    {
        try { return File.Exists(UxPlayExe); } catch { return false; }
    }

    static Process[] UxPlayProcesses()
    {
        try
        {
            string expected = Path.GetFullPath(UxPlayExe);
            var list = new System.Collections.Generic.List<Process>();
            foreach (var p in Process.GetProcessesByName("uxplay"))
            {
                bool ours = false;
                try
                {
                    string path = p.MainModule.FileName;
                    ours = !string.IsNullOrEmpty(path) &&
                        string.Equals(Path.GetFullPath(path), expected, StringComparison.OrdinalIgnoreCase);
                }
                catch { }
                if (ours) list.Add(p); else try { p.Dispose(); } catch { }
            }
            return list.ToArray();
        }
        catch { return new Process[0]; }
    }

    static string UxPlayInstalledVersion()
    {
        try
        {
            if (File.Exists(UxPlayVersionFile))
            {
                string v = File.ReadAllText(UxPlayVersionFile).Trim();
                if (v.Length > 0) return v;
            }
        }
        catch { }
        if (UxPlayInstalled())
        {
            try
            {
                string v = FileVersionInfo.GetVersionInfo(UxPlayExe).ProductVersion;
                if (string.IsNullOrEmpty(v)) v = FileVersionInfo.GetVersionInfo(UxPlayExe).FileVersion;
                if (!string.IsNullOrEmpty(v)) return v;
            }
            catch { }
            // 旧安装包来自同一个已固定的 UxPlay 1.74 组件地址，补写标记，
            // 这样升级小助手后不会把已有组件显示成“未知”。
            try { File.WriteAllText(UxPlayVersionFile, UxPlayComponentVersion); } catch { }
            return UxPlayComponentVersion;
        }
        return "未知";
    }

    static bool AirPlayRunning()
    {
        var ps = UxPlayProcesses();
        foreach (var p in ps) { try { p.Dispose(); } catch { } }
        return ps.Length > 0;
    }

    static string AirPlayStatusLine()
    {
        if (!UxPlayInstalled()) return "未安装投屏组件";
        string v = UxPlayInstalledVersion();
        return AirPlayRunning() ? "投屏运行中（" + AirPlayName + "，UxPlay " + v + "）" : "已安装 UxPlay " + v + "，未运行";
    }

    // 投屏参数（指令通道 airplay set / status 用，与投屏页同一套配置）：
    // decode=auto|hw|sw fps=5|10|15|30|60 sync=low|sync
    // size=portrait|portrait720|landscape audio=on|off h265=on|off
    // topmost=on|off winsize=small|medium|large
    static readonly string[][] AirPlayParamDefs = new string[][]
    {
        new string[] { "decode", "auto", "auto|hw|sw" },
        new string[] { "fps", "30", "5|10|15|30|60" },
        new string[] { "sync", "low", "low|sync" },
        new string[] { "size", "portrait720", "portrait|portrait720|landscape" },
        new string[] { "audio", "off", "on|off" },
        new string[] { "h265", "on", "on|off" },
        new string[] { "topmost", "off", "on|off" },
        new string[] { "winsize", "medium", "small|medium|large" },
    };

    static string AirPlayParamsLine()
    {
        var parts = new System.Collections.Generic.List<string>();
        foreach (string[] def in AirPlayParamDefs)
            parts.Add(def[0] + "=" + AirPlayCfg("airplay_" + def[0], def[1]));
        return string.Join(" ", parts.ToArray());
    }

    // airplay set fps=30 audio=on ...：逐项校验，非法项报错不写；
    // 下次启动投屏生效（运行中改参数需 stop 后 start）。
    static string AirPlaySetParams(string args)
    {
        string[] tokens = (args ?? "").Split(new char[] { ' ' },
            StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return "用法 airplay set fps=30 size=portrait720 audio=off（当前 " +
                   AirPlayParamsLine() + "）";
        var applied = new System.Collections.Generic.List<string>();
        foreach (string token in tokens)
        {
            int eq = token.IndexOf('=');
            if (eq <= 0) throw new Exception("参数格式不对：" + token + "（应为 key=value）");
            string key = token.Substring(0, eq).Trim().ToLowerInvariant();
            string value = token.Substring(eq + 1).Trim().ToLowerInvariant();
            string[] def = null;
            foreach (string[] d in AirPlayParamDefs)
                if (d[0] == key) { def = d; break; }
            if (def == null)
                throw new Exception("未知投屏参数 " + key + "（可设 decode/fps/sync/size/audio/h265/topmost/winsize）");
            bool ok = false;
            foreach (string v in def[2].Split('|'))
                if (v == value) { ok = true; break; }
            if (!ok) throw new Exception("投屏参数 " + key + " 取值不对：" + value + "（可选 " + def[2] + "）");
            WriteConfigValue("airplay_" + key, value);
            applied.Add(key + "=" + value);
        }
        return "投屏参数已设置 " + string.Join(" ", applied.ToArray()) +
               (AirPlayRunning() ? "（运行中，下次启动生效：stop 后 start）" : "（下次启动生效）");
    }

    static string AirPlayGuideText()
    {
        return "• 组件不打包进小助手：点「一键安装UxPlay」自动下载安装。\r\n\r\n" +
            "• iPhone / iPad：点「启动/重启」，控制中心 → 屏幕镜像 → 选 " + AirPlayName + "。\r\n\r\n" +
            "• 安卓：不支持 AirPlay，用手机自带「无线投屏」（Miracast）投到 Windows「连接」应用。\r\n\r\n" +
            "• 手机和电脑同一 Wi-Fi；UxPlay 为 GPL-3.0 开源，许可证随组件包附带。";
    }

    // 一键安装：自动下载组件包、解压到 UxPlayDir。progress 回调 0-100（-1=解压中）。
    static string AirPlayInstall(Action<int> progress)
    {
        if (AirPlayRunning()) return "投屏运行中，先停止再安装/更新组件";
        string zip = Path.Combine(AppDir, "uxplay-win64.zip");
        try
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            using (var wc = new System.Net.WebClient())
            {
                wc.Headers.Add("User-Agent", "MuseHelper");
                var done = new System.Threading.ManualResetEvent(false);
                Exception err = null;
                wc.DownloadProgressChanged += delegate(object o, System.Net.DownloadProgressChangedEventArgs e)
                { if (progress != null) progress(e.ProgressPercentage); };
                wc.DownloadFileCompleted += delegate(object o, System.ComponentModel.AsyncCompletedEventArgs e)
                { err = e.Error; done.Set(); };
                wc.DownloadFileAsync(new Uri(UxPlayDownloadUrl), zip);
                done.WaitOne();
                if (err != null) return "下载失败：" + err.Message;
            }
            if (progress != null) progress(-1);
            Directory.CreateDirectory(UxPlayDir);
            var psi = new ProcessStartInfo();
            psi.FileName = "tar.exe";
            psi.Arguments = "-xf \"" + zip + "\" -C \"" + UxPlayDir + "\"";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (var pr = Process.Start(psi)) { pr.WaitForExit(); if (pr.ExitCode != 0) return "解压失败（tar 退出码 " + pr.ExitCode + "）"; }
            try { File.Delete(zip); } catch { }
            try { File.Delete(Path.Combine(UxPlayDir, "gst-registry.bin")); } catch { }
            if (!UxPlayInstalled()) return "解压完成但没找到 uxplay.exe，组件包可能不完整";
            try { File.WriteAllText(UxPlayVersionFile, UxPlayComponentVersion); } catch { }
            AirPlayWriteRecommended();  // 安装后默认配置 = 推荐配置
            return "投屏组件安装完成，点「启动投屏」即可";
        }
        catch (Exception ex) { return "安装失败：" + ex.Message; }
    }

    // 投屏配置（存 muse-helper-config.txt，投屏页可调，下次启动生效）：
    // airplay_decode=auto|hw|sw，airplay_fps=5|10|15|30|60，airplay_sync=low|sync
    // airplay_size=portrait|portrait720|landscape，airplay_audio=on|off
    static string AirPlayCfg(string key, string def)
    {
        string v = ReadConfigValue(key);
        return string.IsNullOrEmpty(v) ? def : v;
    }

    // 参数说明：
    // -reset 0 关键：UxPlay 默认 -reset 5，手机 15 秒没回应 NTP 探测就判定离线、
    //   主动重置断开投屏；解码卡顿时更容易触发，这就是"投一会儿自己断"的根因。
    //   设 0 永不因静默断开，只由用户手动停。
    // -vsync no（低延迟）：不等时间戳同步、到帧即显示；sync 为 UxPlay 默认同步模式。
    // d3d11 硬件解码+渲染，避免默认 decodebin 落到软件解码造成卡顿和延迟累积；
    // -vc d3d11convert 让色彩转换也在 GPU 上做，默认 videoconvert 会把硬件解码的
    // 每帧下载回内存再上传，是硬件解码还卡/延迟大的主要原因。
    // -s 请求的分辨率决定手机发来的画面画布：默认 1920x1080 横屏画布时，竖屏
    // App（抖音等）被塞进横画布中间一条，画面缩小、弹幕看不清。默认请求竖屏
    // 1080x1920，手机画面填满竖窗口，弹幕就是画面的一部分、跟着一起放大滚动。
    // 2026-12-26 实测日志：同步模式（vsync 默认）依赖 NTP 时钟对齐，日志里
    // 手机 feedback 持续超时、NTP 包无效，时间戳对不齐时 GStreamer 会丢帧/
    // 等帧，表现为卡顿+音画不同步。低延迟模式 -vsync no 到帧即播、不丢帧，
    // 音画都尽快播反而更齐，作默认。-al 是报给手机的音频延迟，默认 0.25，
    // 之前压到 0.1 音频缓冲太小易 underrun，恢复默认。音频显式 wasapi2sink
    // 走 Windows 低延迟音频通道。默认 720x1280@30：抖音等竖屏源多为 30fps，
    // 请求 60 只会让手机多编码、多占带宽，抖动更大。
    // 推荐默认配置：UxPlay 安装后 / 首次使用都写这套（fps 30、720p 竖屏、低延迟、关音频）。
    static void AirPlayWriteRecommended()
    {
        WriteConfigValue("airplay_decode", "auto");
        WriteConfigValue("airplay_sync", "low");
        WriteConfigValue("airplay_fps", "30");
        WriteConfigValue("airplay_size", "portrait720");
        WriteConfigValue("airplay_audio", "off");
        WriteConfigValue("airplay_h265", "on");
        WriteConfigValue("airplay_tuned", "3");
    }

    static void AirPlayTuneOnce()
    {
        string tuned = ReadConfigValue("airplay_tuned");
        if (tuned == "3") return;
        if (tuned == "2")
        {
            // v3 迁移：H.265 改默认开（新手机硬发 HEVC，不开投上就断；
            // 开只是多广播一个能力，老手机照样 H.264）。只动这一项，
            // 不覆盖用户其他投屏设置。
            WriteConfigValue("airplay_h265", "on");
            WriteConfigValue("airplay_tuned", "3");
            return;
        }
        AirPlayWriteRecommended();
    }

    // 找物理网卡 MAC：优先默认路由出口 IP 对应的物理网卡，
    // 其次第一块带网关的物理网卡。找不到返回空（让 UxPlay 自己挑）。
    static string AirPlayPhysicalMac()
    {
        try
        {
            string defaultIp = "";
            try
            {
                using (var udp = new System.Net.Sockets.UdpClient())
                {
                    udp.Connect("8.8.8.8", 53);
                    defaultIp = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint).Address.ToString();
                }
            }
            catch { }
            string fallback = "";
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                string desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                bool virt = desc.Contains("hyper-v") || desc.Contains("virtual") ||
                    desc.Contains("tailscale") || desc.Contains("tun") || desc.Contains("docker") ||
                    desc.Contains("vmware") || desc.Contains("virtualbox") || desc.Contains("wintun") ||
                    desc.Contains("clash") || desc.Contains("mihomo") || desc.Contains("meta");
                if (virt) continue;
                var props = nic.GetIPProperties();
                string ip = "", gw = "";
                foreach (var ua in props.UnicastAddresses)
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        ip = ua.Address.ToString();
                foreach (var g in props.GatewayAddresses)
                    if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        gw = g.Address.ToString();
                if (ip.Length == 0) continue;
                byte[] macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                if (macBytes.Length != 6) continue;
                string mac = string.Join(":", Array.ConvertAll(macBytes,
                    delegate(byte b) { return b.ToString("x2"); }));
                if (ip == defaultIp) return mac;
                if (fallback.Length == 0 && gw.Length > 0) fallback = mac;
            }
            return fallback;
        }
        catch { return ""; }
    }

    static string AirPlayArgs(bool hw)
    {
        AirPlayTuneOnce();
        string fpsCfg = AirPlayCfg("airplay_fps", "30");
        string fps = (fpsCfg == "5" || fpsCfg == "10" || fpsCfg == "15" ||
                      fpsCfg == "30" || fpsCfg == "60") ? fpsCfg : "30";
        string sync = AirPlayCfg("airplay_sync", "low") == "sync" ? "" : "-vsync no ";
        string dec = hw ? "-vd d3d11h264dec -vc d3d11convert -vs d3d11videosink " : "-avdec ";
        string sizeCfg = AirPlayCfg("airplay_size", "portrait720");
        string size = sizeCfg == "landscape" ? "1920x1080" : (sizeCfg == "portrait" ? "1080x1920" : "720x1280");
        // 音频默认关：-as 0 是 UxPlay 的「关音频，只留视频流」；开了才走 wasapi2sink 输出到 Windows。
        string audio = AirPlayCfg("airplay_audio", "off") == "on" ? "-as wasapi2sink " : "-as 0 ";
        // -h265：开启 ScreenMultiCodec（HEVC，最高 4K）；UxPlay 会为 h265 另建一条管线并把
        // 管线里的 h264 解码器名换成 h265（d3d11h264dec → d3d11h265dec）。
        string h265 = AirPlayCfg("airplay_h265", "on") == "on" ? "-h265 " : "";
        // 指定物理网卡 MAC：UxPlay 自己挑 MAC 时会挑到 Hyper-V/WSL 虚拟网卡，
        // 身份和广播都容易走错；小助手按默认路由的物理网卡传 -m 固定下来。
        string mac = AirPlayPhysicalMac();
        string m = mac.Length > 0 ? "-m " + mac + " " : "";
        return m + h265 + dec + audio + sync + "-s " + size + "@" + fps + " -fps " + fps + " -reset 0";
    }

    // uxplay.log 轮转：单文件上限 2MB，超了把当前日志改名为 uxplay.log.1
    // （覆盖旧的 .1），新日志从空文件续写。启动投屏时查一次，运行中每写
    // 200 行查一次，长投挂机日志也不会无限长大。只保留一份历史。
    const long AirPlayLogMaxBytes = 2 * 1024 * 1024;
    static int AirPlayLogLinesSinceCheck = 0;

    static void AirPlayRotateLog(string log)
    {
        try
        {
            var fi = new FileInfo(log);
            if (!fi.Exists || fi.Length < AirPlayLogMaxBytes) return;
            string bak = log + ".1";
            try { if (File.Exists(bak)) File.Delete(bak); } catch { }
            File.Move(log, bak);
        }
        catch { }
    }

    static void AirPlayLogAppend(string log, object logLock, string text)
    {
        try
        {
            lock (logLock)
            {
                if (++AirPlayLogLinesSinceCheck >= 200)
                {
                    AirPlayLogLinesSinceCheck = 0;
                    AirPlayRotateLog(log);
                }
                File.AppendAllText(log, text);
            }
        }
        catch { }
    }

    static bool AirPlayLogContains(string log, string text)
    {
        try
        {
            if (!File.Exists(log)) return false;
            string all = File.ReadAllText(log);
            return all.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }

    static bool AirPlayLaunch(string extraArgs)
    {
        var psi = new ProcessStartInfo();
        psi.FileName = UxPlayExe;
        psi.Arguments = "-n " + AirPlayName + " -nh " + extraArgs;
        psi.WorkingDirectory = UxPlayDir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        try { psi.EnvironmentVariables["PATH"] = UxPlayDir + ";" + Environment.GetEnvironmentVariable("PATH"); } catch { }
        string plug = Path.Combine(UxPlayDir, "lib\\gstreamer-1.0");
        if (Directory.Exists(plug)) psi.EnvironmentVariables["GST_PLUGIN_PATH"] = plug;
        string scanner = Path.Combine(UxPlayDir, "libexec\\gstreamer-1.0\\gst-plugin-scanner.exe");
        if (File.Exists(scanner)) psi.EnvironmentVariables["GST_PLUGIN_SCANNER"] = scanner;
        psi.EnvironmentVariables["GST_REGISTRY"] = Path.Combine(UxPlayDir, "gst-registry.bin");
        AirPlayFirewallAllow();
        string log = Path.Combine(UxPlayDir, "uxplay.log");
        AirPlayRotateLog(log);
        var proc = Process.Start(psi);
        if (proc == null) return false;
        try { proc.PriorityClass = ProcessPriorityClass.High; } catch { }
        var logLock = new object();
        try
        {
            proc.EnableRaisingEvents = true;
            proc.Exited += delegate
            {
                AirPlayLogAppend(log, logLock, "--- uxplay exited, code=" + proc.ExitCode + " ---\r\n");
            };
        }
        catch { }
        AirPlayLogAppend(log, logLock, "--- start " + extraArgs + " ---\r\n");
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try { string line; while ((line = proc.StandardOutput.ReadLine()) != null) AirPlayLogAppend(log, logLock, line + "\r\n"); } catch { }
        });
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try { string line; while ((line = proc.StandardError.ReadLine()) != null) AirPlayLogAppend(log, logLock, line + "\r\n"); } catch { }
        });
        // 进程启动不等于 UxPlay 已经完成初始化。必须等到 UxPlay
        // 写出 Initialized server socket(s) 后才报告成功，避免手机立刻搜索时
        // 服务还没有完成 mDNS/监听初始化。
        for (int i = 0; i < 80; i++)
        {
            try { if (proc.HasExited) return false; } catch { }
            if (AirPlayRunning() && AirPlayLogContains(log, "Initialized server socket(s)")) return true;
            System.Threading.Thread.Sleep(250);
        }
        return false;
    }

    static string AirPlayStart()
    {
        if (!UxPlayInstalled())
            return "未安装投屏组件，点「一键安装投屏组件」自动下载安装";
        if (AirPlayRunning()) return "投屏已在运行（" + AirPlayName + "）";
        string log = Path.Combine(UxPlayDir, "uxplay.log");
        try { File.WriteAllText(log, ""); } catch { }
        string decode = AirPlayCfg("airplay_decode", "auto");
        bool ok;
        if (decode == "sw") ok = AirPlayLaunch(AirPlayArgs(false));
        else
        {
            ok = AirPlayLaunch(AirPlayArgs(true));
            // auto：硬件解码不可用时退软件解码；hw：只用硬件，失败就报错
            if (!ok && AirPlayRunning())
                return "投屏进程已启动但初始化超时，暂不重复启动；请查看 uxplay.log 后重试";
            if (!ok && decode != "hw") ok = AirPlayLaunch(AirPlayArgs(false));
        }
        if (ok)
        {
            DockUxPlayWindowRight();
            AirPlayStartWindowWatch();
            return "投屏已启动，手机屏幕镜像选 " + AirPlayName;
        }
        string tail = "";
        try
        {
            var lines = File.ReadAllLines(log);
            int from = Math.Max(0, lines.Length - 3);
            tail = string.Join(" ", lines, from, lines.Length - from);
        }
        catch { }
        return "投屏启动后退出" + (tail.Length > 0 ? "：" + tail : "，日志在组件目录 uxplay.log");
    }

    static bool AirPlayFirewallRuleExists(string name)
    {
        try
        {
            var psi = new ProcessStartInfo();
            psi.FileName = "netsh.exe";
            psi.Arguments = "advfirewall firewall show rule name=\"" + name + "\"";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            using (var pr = Process.Start(psi))
            {
                string output = pr.StandardOutput.ReadToEnd();
                pr.WaitForExit(5000);
                return output.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 &&
                    output.IndexOf("No rules", StringComparison.OrdinalIgnoreCase) < 0 &&
                    output.IndexOf("没有规则", StringComparison.OrdinalIgnoreCase) < 0;
            }
        }
        catch { return false; }
    }

    static void AirPlayFirewallAllow()
    {
        try
        {
            string[] names = new string[] { "MuseHelper UxPlay In", "MuseHelper UxPlay Out" };
            string[] dirs = new string[] { "in", "out" };
            for (int i = 0; i < names.Length; i++)
            {
                // 先查后加。策略禁止写防火墙时，已有规则不会被破坏。
                if (AirPlayFirewallRuleExists(names[i])) continue;
                var add = new ProcessStartInfo();
                add.FileName = "netsh.exe";
                add.Arguments = "advfirewall firewall add rule name=\"" + names[i] + "\" dir=" + dirs[i] +
                    " action=allow program=\"" + UxPlayExe + "\" enable=yes profile=any";
                add.UseShellExecute = false;
                add.CreateNoWindow = true;
                using (var pr = Process.Start(add)) pr.WaitForExit(5000);
            }
        }
        catch { }
    }

    // 启动/重启按钮：已在运行就先停、等进程退出干净再启动（真重启，
    // 顺带应用最新投屏参数）；未运行就是普通启动。
    static string AirPlayRestart()
    {
        if (!AirPlayRunning()) return AirPlayStart();
        AirPlayStop();
        for (int i = 0; i < 30 && AirPlayRunning(); i++)
            System.Threading.Thread.Sleep(100);
        System.Threading.Thread.Sleep(400);
        string r = AirPlayStart();
        return r.StartsWith("投屏已启动") ? "投屏已重启，手机屏幕镜像选 " + AirPlayName : r;
    }

    // 投屏检测：搜不到/投不上时一键排查。查组件与进程、网卡与默认路由
    // （UxPlay 内置 mDNS 只在默认路由网卡上广播，虚拟网卡抢默认路由时
    // 手机搜不到）、防火墙放行规则、uxplay.log 里实际用的 MAC。
    static string AirPlayDiagnose()
    {
        var sb = new System.Text.StringBuilder();
        var issues = new System.Collections.Generic.List<string>();
        sb.AppendLine("【组件】" + (UxPlayInstalled() ? "已安装" : "未安装") +
            "，UxPlay 进程：" + (AirPlayRunning() ? "运行中" : "未运行"));
        if (!UxPlayInstalled()) issues.Add("投屏组件未安装，先点一键安装UxPlay");
        else if (!AirPlayRunning()) issues.Add("投屏未启动，点启动/重启");

        // 默认路由出口 IP（UDP connect 只选路不发包）
        string defaultIp = "";
        try
        {
            using (var udp = new System.Net.Sockets.UdpClient())
            {
                udp.Connect("8.8.8.8", 53);
                defaultIp = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint).Address.ToString();
            }
        }
        catch { }

        sb.AppendLine();
        sb.AppendLine("【网卡】默认路由出口 IP：" + (defaultIp.Length > 0 ? defaultIp : "未知"));
        string wlanInfo = "";
        try
        {
            wlanInfo = RunCapture("netsh.exe", "wlan show interfaces");
            string[] wl = wlanInfo.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in wl)
            {
                string t = line.Trim();
                if (t.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith("State", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith("状态", StringComparison.OrdinalIgnoreCase)) sb.AppendLine("  " + t);
            }
        }
        catch { }
        string profileInfo = "";
        try
        {
            profileInfo = RunCapture("powershell.exe", "-NoProfile -Command \"Get-NetConnectionProfile | ForEach-Object { $_.InterfaceAlias + '|' + $_.NetworkCategory + '|' + $_.IPv4Connectivity }\"");
            string[] profiles = profileInfo.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in profiles) sb.AppendLine("  网络配置：" + line.Trim());
        }
        catch { }
        if (AirPlayRunning())
        {
            try
            {
                string joins = RunCapture("netsh.exe", "interface ip show joins");
                bool mdns = joins.IndexOf("224.0.0.251", StringComparison.OrdinalIgnoreCase) >= 0;
                sb.AppendLine("  mDNS 组播 224.0.0.251：" + (mdns ? "已加入" : "未发现"));
                if (!mdns) issues.Add("当前没有发现 mDNS 组播加入记录，AirPlay 设备广播可能无法发出");
            }
            catch { }
        }
        else sb.AppendLine("  mDNS 组播：投屏未运行，跳过检查");
        bool defaultVirtual = false, hasLan = false;
        string defaultInterfaceName = "";
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                string ip = "", gw = "";
                foreach (var ua in props.UnicastAddresses)
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        ip = ua.Address.ToString();
                foreach (var g in props.GatewayAddresses)
                    if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        gw = g.Address.ToString();
                if (ip.Length == 0) continue;
                string desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                bool virt = desc.Contains("hyper-v") || desc.Contains("virtual") ||
                    desc.Contains("tailscale") || desc.Contains("tun") || desc.Contains("docker") ||
                    desc.Contains("vmware") || desc.Contains("virtualbox") || desc.Contains("wintun") ||
                    desc.Contains("clash") || desc.Contains("mihomo");
                bool isDefault = ip == defaultIp;
                if (isDefault && virt) defaultVirtual = true;
                if (!virt && gw.Length > 0) hasLan = true;
                if (isDefault) defaultInterfaceName = nic.Name;
                sb.AppendLine((isDefault ? "▶ " : "　") + nic.Name + "  " + ip +
                    (gw.Length > 0 ? "  网关 " + gw : "") + (virt ? "  [虚拟网卡]" : "") +
                    (isDefault ? "  ← 默认路由" : ""));
            }
        }
        catch (Exception ex) { sb.AppendLine("网卡枚举失败：" + ex.Message); }
        if (defaultVirtual)
            issues.Add("默认路由在虚拟网卡上（Clash TUN/Tailscale/Docker/Hyper-V），UxPlay 广播发在虚拟网卡，手机搜不到。退出这些软件或禁用虚拟网卡后重启投屏");
        if (!hasLan)
            issues.Add("没找到带网关的物理网卡，确认电脑已连上与手机同一局域网");
        if (defaultInterfaceName.Length > 0 && profileInfo.Length > 0)
        {
            string[] profiles = profileInfo.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in profiles)
            {
                string t = line.Trim();
                if (t.StartsWith(defaultInterfaceName + "|", StringComparison.OrdinalIgnoreCase) &&
                    t.IndexOf("|Public|", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    issues.Add("默认路由网卡是 Windows 公用网络，建议改为专用网络后重启投屏；虚拟网卡的公用网络不会单独触发此提示");
                    break;
                }
            }
        }

        // uxplay.log 实际 MAC
        try
        {
            string log = Path.Combine(UxPlayDir, "uxplay.log");
            if (File.Exists(log))
            {
                string mac = "";
                foreach (string line in File.ReadAllLines(log))
                    if (line.Contains("MAC address")) mac = line.Trim();
                if (mac.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("【UxPlay 日志】" + mac);
                    if (mac.ToLowerInvariant().Contains("00:15:5d"))
                        issues.Add("UxPlay 用的是 Hyper-V 虚拟网卡 MAC，广播走错网卡");
                }
            }
        }
        catch { }

        // 防火墙规则
        bool fwRule = false;
        try
        {
            var psi = new ProcessStartInfo();
            psi.FileName = "netsh.exe";
            psi.Arguments = "advfirewall firewall show rule name=\"MuseHelper UxPlay In\"";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            using (var pr = Process.Start(psi))
            {
                string outp = pr.StandardOutput.ReadToEnd();
                pr.WaitForExit(5000);
                fwRule = outp.IndexOf("MuseHelper UxPlay", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    outp.IndexOf("No rules", StringComparison.OrdinalIgnoreCase) < 0 &&
                    outp.IndexOf("没有规则", StringComparison.OrdinalIgnoreCase) < 0;
            }
        }
        catch { }
        if (!fwRule) fwRule = AirPlayFirewallRuleExists("MuseHelper UxPlay");
        bool fwOutRule = false;
        try
        {
            var psi = new ProcessStartInfo();
            psi.FileName = "netsh.exe";
            psi.Arguments = "advfirewall firewall show rule name=\"MuseHelper UxPlay Out\"";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            using (var pr = Process.Start(psi))
            {
                string outp = pr.StandardOutput.ReadToEnd();
                pr.WaitForExit(5000);
                fwOutRule = outp.IndexOf("MuseHelper UxPlay Out", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    outp.IndexOf("No rules", StringComparison.OrdinalIgnoreCase) < 0 &&
                    outp.IndexOf("没有规则", StringComparison.OrdinalIgnoreCase) < 0;
            }
        }
        catch { }
        sb.AppendLine();
        sb.AppendLine("【防火墙】UxPlay 入站/出站规则：" + (fwRule ? "入站已存在" : "入站缺失") + " / " + (fwOutRule ? "出站已存在" : "出站缺失"));
        if (!fwRule || !fwOutRule)
            issues.Add("防火墙缺少 UxPlay 入站或出站放行规则，重启投屏会自动修复；也可手动放行 uxplay.exe（专用+公用）");

        sb.AppendLine();
        if (issues.Count == 0)
            sb.AppendLine("【结论】电脑这边没发现明显问题。确认手机与电脑同一局域网、同一网段，路由器没开 AP/客户端隔离，再重启投屏试。");
        else
        {
            sb.AppendLine("【结论】发现 " + issues.Count + " 个问题：");
            for (int i = 0; i < issues.Count; i++)
                sb.AppendLine((i + 1) + ". " + issues[i]);
        }
        return sb.ToString();
    }

    static string AirPlayStop()
    {
        var ps = UxPlayProcesses();
        if (ps.Length == 0) return "投屏未运行";
        int killed = 0;
        foreach (var p in ps)
        {
            try { p.Kill(); killed++; } catch { }
            try { p.Dispose(); } catch { }
        }
        return killed > 0 ? "投屏已停止" : "停止失败，可能需要管理员权限";
    }

    static void AirPlayOpenDownload()
    {
        try { Process.Start(UxPlayDownloadUrl); } catch { }
    }

    // 卸载投屏组件：若在跑先停掉，再删 uxplay 目录和下载的 zip。
    static string AirPlayUninstall()
    {
        try
        {
            if (AirPlayRunning()) { AirPlayStop(); System.Threading.Thread.Sleep(600); }
            if (Directory.Exists(UxPlayDir)) Directory.Delete(UxPlayDir, true);
            string zip = Path.Combine(AppDir, "uxplay-win64.zip");
            try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            try { if (File.Exists(UxPlayVersionFile)) File.Delete(UxPlayVersionFile); } catch { }
            return UxPlayInstalled() ? "卸载失败：目录还在" : "投屏组件已卸载";
        }
        catch (Exception ex) { return "卸载失败：" + ex.Message; }
    }

    static void AirPlayOpenFolder()
    {
        try
        {
            Directory.CreateDirectory(UxPlayDir);
            Process.Start("explorer.exe", "\"" + UxPlayDir + "\"");
        }
        catch { }
    }

    // 投屏窗口默认 420×800，停靠屏幕右边、垂直居中（上下不撑满），
    // 右边缘留 12px；横屏模式交换为 800×420。屏幕更小时按工作区收缩。
    // UxPlay 窗口要等手机连上才出现，后台轮询找到后定位，稍后再校正一次
    // （流开始时 GStreamer 可能按视频尺寸重置窗口）。
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    static IntPtr FindUxPlayWindow()
    {
        var pids = new System.Collections.Generic.HashSet<uint>();
        foreach (var p in UxPlayProcesses())
        {
            try { pids.Add((uint)p.Id); } catch { }
            try { p.Dispose(); } catch { }
        }
        if (pids.Count == 0) return IntPtr.Zero;
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pids.Contains(pid) && IsWindowVisible(h)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // 投屏窗口尺寸（竖屏的宽×高；横屏时宽高互换）：小 420×800 / 中 480×854 / 大 540×960 / 特大 560×996 / 超大 600×1067。
    // 默认「中」；特大按 1920×1080 屏的工作区（高 1020，留 24 边距）取最大；超大超过工作区，贴满屏幕高（会盖住任务栏）。
    static void AirPlayWinSize(out int pw, out int ph)
    {
        string s = AirPlayCfg("airplay_winsize", "medium");
        if (s == "huge") { pw = 600; ph = 1067; }
        else if (s == "large") { pw = 540; ph = 960; }
        else if (s == "xlarge") { pw = 560; ph = 996; }
        else if (s == "medium") { pw = 480; ph = 854; }
        else { pw = 420; ph = 800; }
    }

    // 投屏状态短句（投屏页状态卡用，精简版）；托盘/指令里仍用 AirPlayStatusLine()。
    static string AirPlayStateShort()
    {
        if (!UxPlayInstalled()) return "未安装";
        if (!AirPlayRunning()) return "未运行";
        // UxPlay 进程存在不代表手机已经连上；窗口出现后才视为已有投屏会话。
        return FindUxPlayWindow() != IntPtr.Zero ? "运行中 · 手机已连接" : "运行中 · 等待手机";
    }

    // 状态提示文字（跟状态同步）：状态一变就换成对应这句。
    static string AirPlayDefaultHint()
    {
        if (!UxPlayInstalled()) return "点「一键安装 UxPlay」下载投屏组件";
        if (!AirPlayRunning()) return "投屏已停止 · 点击「启动/重启」后，在手机控制中心选择「屏幕镜像」";
        return FindUxPlayWindow() != IntPtr.Zero
            ? "手机已连接 · 投屏窗口正在显示"
            : "投屏服务已运行 · 等待手机控制中心 → 屏幕镜像 → 选择 " + AirPlayName;
    }

    static void PositionUxPlayWindow(IntPtr h)
    {
        try
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            bool landscape = AirPlayCfg("airplay_size", "portrait") == "landscape";
            int pw, ph; AirPlayWinSize(out pw, out ph);
            int width = landscape ? ph : pw;
            int height = landscape ? pw : ph;
            if (height > Screen.PrimaryScreen.Bounds.Height - 8) { height = Screen.PrimaryScreen.Bounds.Height - 8; width = landscape ? (int)(height * (double)ph / pw) : (int)(height * (double)pw / ph); }
            if (width > wa.Width - 24) { width = wa.Width - 24; height = landscape ? (int)(width * (double)pw / ph) : (int)(width * (double)ph / pw); }
            int x = wa.Right - width - 12;
            int y = Math.Max(Screen.PrimaryScreen.Bounds.Top, wa.Top + (wa.Height - height) / 2);
            SetWindowPos(h, IntPtr.Zero, x, y, width, height, 0x0004 /*SWP_NOZORDER*/ | 0x0010 /*SWP_NOACTIVATE*/);
        }
        catch { }
    }

    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);

    // 窗口置顶：运行中实时生效（SetWindowPos 改的是窗口属性，不用重启 UxPlay）。
    // 返回是否找到了投屏窗口并已设置。
    static bool AirPlayApplyTopmost(bool on)
    {
        try
        {
            IntPtr h = FindUxPlayWindow();
            if (h == IntPtr.Zero) return false;
            SetWindowPos(h, on ? new IntPtr(-1) : new IntPtr(-2), 0, 0, 0, 0,
                0x0001 /*SWP_NOSIZE*/ | 0x0002 /*SWP_NOMOVE*/ | 0x0010 /*SWP_NOACTIVATE*/);
            return true;
        }
        catch { return false; }
    }

    // 复位窗口：拉回主屏右侧、默认大小（竖屏 420×800 / 横屏 800×420）。不重启投屏、不断流。
    static string AirPlayResetWindow()
    {
        IntPtr h = FindUxPlayWindow();
        if (h == IntPtr.Zero)
            return AirPlayRunning() ? "投屏窗口还没出现（手机连上后才出现）" : "投屏没在运行";
        try { if (IsIconic(h)) ShowWindow(h, 9); } catch { }   // SW_RESTORE
        PositionUxPlayWindow(h);
        try { SetForegroundWindow(h); } catch { }
        return "投屏窗口已复位到屏幕右侧、默认大小";
    }

    static void DockUxPlayWindowRight()
    {
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                // 等窗口出现（手机连上后才出现）：最多等 180 秒；找到后定位，并把
                // 窗口置顶设置应用一次（不持续强制，之后靠设置切换实时改）。
                for (int i = 0; i < 180; i++)
                {
                    if (!AirPlayRunning()) return;
                    IntPtr h = FindUxPlayWindow();
                    if (h != IntPtr.Zero)
                    {
                        PositionUxPlayWindow(h);
                        if (AirPlayCfg("airplay_topmost", "off") == "on") AirPlayApplyTopmost(true);
                        System.Threading.Thread.Sleep(2000);
                        h = FindUxPlayWindow();
                        if (h != IntPtr.Zero) PositionUxPlayWindow(h);
                        return;
                    }
                    System.Threading.Thread.Sleep(1000);
                }
            }
            catch { }
        });
    }

    // ===== 3 秒一次的后台观察线程：① 置顶状态与配置对齐 ② 横/竖屏画面 → 改窗口大小 =====
    // 不移动窗口位置：位置由用户手动控制（想拖就拖），只有「复位窗口」按钮/托盘项才会拉回右侧。
    [StructLayout(LayoutKind.Sequential)]
    struct WINRECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out WINRECT lpRect);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out WINRECT lpRect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    static bool uxWatchRunning = false;

    static void AirPlayStartWindowWatch()
    {
        if (uxWatchRunning) return;
        uxWatchRunning = true;
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                while (AirPlayRunning())
                {
                    System.Threading.Thread.Sleep(3000);
                    IntPtr h = FindUxPlayWindow();
                    if (h == IntPtr.Zero) continue;
                    try { AirPlayEnsureTopmost(h); } catch { }
                    try { AirPlayEnsureTitle(h); } catch { }
                    try { AirPlayEnsureIcon(h); } catch { }
                    if (AirPlayCfg("airplay_auto_orient", "on") == "on")
                        try { AirPlayAdaptOrientation(h); } catch { }
                }
            }
            catch { }
            finally { uxWatchRunning = false; }
        });
    }

    // 置顶状态校正：配置 on 但窗口不是 TOPMOST（手机重连窗口重建后）→ 重新置顶；配置 off 但窗口是 TOPMOST → 取消。
    static void AirPlayEnsureTopmost(IntPtr h)
    {
        bool want = AirPlayCfg("airplay_topmost", "off") == "on";
        long ex = GetWindowLongPtr(h, -20 /*GWL_EXSTYLE*/).ToInt64();
        bool isTop = (ex & 0x8 /*WS_EX_TOPMOST*/) != 0;
        if (want == isTop) return;
        SetWindowPos(h, want ? new IntPtr(-1) : new IntPtr(-2), 0, 0, 0, 0,
            0x0001 /*SWP_NOSIZE*/ | 0x0002 /*SWP_NOMOVE*/ | 0x0010 /*SWP_NOACTIVATE*/);
    }

    // 窗口标题：GStreamer d3d11videosink 默认叫 "Direct3D11 renderer"，改成和投屏设备名一致。
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetWindowText(IntPtr hWnd, string lpString);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    static void AirPlayEnsureTitle(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(128);
        GetWindowText(h, sb, 128);
        if (sb.ToString() == AirPlayName) return;
        SetWindowText(h, AirPlayName);
    }

    // 窗口图标：GStreamer 窗口默认没有小助手的图标，用 WM_SETICON 把标题栏/任务栏图标换成小助手自己的。
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);
    static Icon uxIconRef;
    static IntPtr uxIconAppliedFor = IntPtr.Zero;

    static void AirPlayEnsureIcon(IntPtr h)
    {
        if (uxIconAppliedFor == h) return;
        if (uxIconRef == null)
        {
            try { uxIconRef = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            if (uxIconRef == null) return;
        }
        SendMessage(h, 0x0080 /*WM_SETICON*/, (IntPtr)1 /*ICON_BIG*/, uxIconRef.Handle);
        SendMessage(h, 0x0080 /*WM_SETICON*/, (IntPtr)0 /*ICON_SMALL*/, uxIconRef.Handle);
        uxIconAppliedFor = h;
    }

    static Bitmap uxPixBmp;
    static byte[] uxPixBuf;

    // 画面内容方向：抓客户区，找非黑像素的包围盒；宽 > 高 → 横屏画面（竖窗口里上下留黑边的那种）。
    static bool UxPlayContentIsLandscape(IntPtr h)
    {
        WINRECT cr;
        if (!GetClientRect(h, out cr)) return false;
        int cw = cr.Right - cr.Left, ch = cr.Bottom - cr.Top;
        if (cw <= 8 || ch <= 8) return false;
        POINT o = new POINT();
        if (!ClientToScreen(h, ref o)) return false;
        try
        {
            if (uxPixBmp == null || uxPixBmp.Width != cw || uxPixBmp.Height != ch)
            {
                if (uxPixBmp != null) { uxPixBmp.Dispose(); uxPixBmp = null; }
                uxPixBmp = new Bitmap(cw, ch, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            }
            using (var g = Graphics.FromImage(uxPixBmp))
                g.CopyFromScreen(o.X, o.Y, 0, 0, new Size(cw, ch));
            var bd = uxPixBmp.LockBits(new Rectangle(0, 0, cw, ch),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride, need = stride * ch;
                if (uxPixBuf == null || uxPixBuf.Length < need) uxPixBuf = new byte[need];
                Marshal.Copy(bd.Scan0, uxPixBuf, 0, need);
                int stepX = Math.Max(4, cw / 50), stepY = Math.Max(4, ch / 50);
                // 跳过客户区边缘（窗口边框/圆角有零星亮像素，会把包围盒撑满整个窗口）
                int mx = Math.Max(4, cw / 40), my = Math.Max(4, ch / 40);
                int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
                for (int y = my; y < ch - my; y += stepY)
                    for (int x = mx; x < cw - mx; x += stepX)
                    {
                        int i = y * stride + x * 4;
                        if (uxPixBuf[i] > 20 || uxPixBuf[i + 1] > 20 || uxPixBuf[i + 2] > 20)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                if (maxX < 0) return false;   // 全黑：没画面，不判断
                int bw = maxX - minX + stepX, bh = maxY - minY + stepY;
                return bw > bh * 1.15;
            }
            finally { uxPixBmp.UnlockBits(bd); }
        }
        catch { return false; }
    }

    // 只改大小（横屏 800×420 / 竖屏 420×800），左上角位置保持不动；方向没变就不动窗口。
    static void AirPlayAdaptOrientation(IntPtr h)
    {
        if (IsIconic(h)) return;
        WINRECT wr;
        if (!GetWindowRect(h, out wr)) return;
        int w = wr.Right - wr.Left, hh = wr.Bottom - wr.Top;
        bool landscape = UxPlayContentIsLandscape(h);
        int pw, ph; AirPlayWinSize(out pw, out ph);
        int tw = landscape ? ph : pw, th = landscape ? pw : ph;
        if (Math.Abs(w - tw) <= 2 && Math.Abs(hh - th) <= 2) return;
        int x = wr.Left, y = wr.Top;
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        if (x + tw > wa.Right) x = Math.Max(wa.Left, wa.Right - tw);
        if (y + th > wa.Bottom) y = Math.Max(wa.Top, wa.Bottom - th);
        SetWindowPos(h, IntPtr.Zero, x, y, tw, th, 0x0004 /*SWP_NOZORDER*/ | 0x0010 /*SWP_NOACTIVATE*/);
    }

    // 改了「窗口尺寸」设置后立即套到当前窗口：方向按窗口现有形状（宽>高=横屏）保持，位置不动（越界才钳一下）。
    static void AirPlayApplyWindowSize()
    {
        IntPtr h = FindUxPlayWindow();
        if (h == IntPtr.Zero) return;
        WINRECT wr;
        if (!GetWindowRect(h, out wr)) return;
        int w = wr.Right - wr.Left, hh = wr.Bottom - wr.Top;
        bool landscape = w > hh;
        int pw, ph; AirPlayWinSize(out pw, out ph);
        int tw = landscape ? ph : pw, th = landscape ? pw : ph;
        if (Math.Abs(w - tw) <= 2 && Math.Abs(hh - th) <= 2) return;
        int x = wr.Left, y = wr.Top;
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        if (x + tw > wa.Right) x = Math.Max(wa.Left, wa.Right - tw);
        if (y + th > wa.Bottom) y = Math.Max(wa.Top, wa.Bottom - th);
        SetWindowPos(h, IntPtr.Zero, x, y, tw, th, 0x0004 /*SWP_NOZORDER*/ | 0x0010 /*SWP_NOACTIVATE*/);
    }
}
