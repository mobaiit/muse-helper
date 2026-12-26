using System;
using System.Diagnostics;
using System.IO;

// 投屏（AirPlay 接收）组件管理：UxPlay 单独下载，不打包进小助手 exe，
// 约定放在 %LOCALAPPDATA%\MuseHelper\uxplay\uxplay.exe（连同其 DLL 一起）。
// 小助手只负责检测、引导安装、启动/停止和状态显示，保持 exe 小体积。
partial class MuseHelper
{
    static string UxPlayDir { get { return Path.Combine(AppDir, "uxplay"); } }
    static string UxPlayExe { get { return Path.Combine(UxPlayDir, "uxplay.exe"); } }
    const string UxPlayDownloadUrl = "https://github.com/mobaiit/muse-helper/releases/download/v1.3.0/uxplay-win64.zip";
    const string AirPlayName = "Muse-AirPlay";

    static bool UxPlayInstalled()
    {
        try { return File.Exists(UxPlayExe); } catch { return false; }
    }

    static Process[] UxPlayProcesses()
    {
        try { return Process.GetProcessesByName("uxplay"); }
        catch { return new Process[0]; }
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
        return AirPlayRunning() ? "投屏运行中（" + AirPlayName + "）" : "已安装，未运行";
    }

    static string AirPlayGuideText()
    {
        return "投屏组件（UxPlay）不打包在小助手里，点「一键安装投屏组件」自动下载安装。\r\n" +
            "装完点「启动投屏」，手机控制中心 → 屏幕镜像 → 选 " + AirPlayName + "。\r\n" +
            "手机和电脑要在同一个 Wi-Fi。组件为 GPL-3.0 开源软件，许可证随组件包附带。";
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
            return UxPlayInstalled() ? "投屏组件安装完成，点「启动投屏」即可" : "解压完成但没找到 uxplay.exe，组件包可能不完整";
        }
        catch (Exception ex) { return "安装失败：" + ex.Message; }
    }

    // 投屏配置（存 muse-helper-config.txt，投屏页可调，下次启动生效）：
    // airplay_decode=auto|hw|sw，airplay_fps=30|60，airplay_sync=low|sync
    // airplay_size=portrait|portrait720|landscape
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
    static string AirPlayArgs(bool hw)
    {
        string fps = AirPlayCfg("airplay_fps", "60") == "30" ? "30" : "60";
        string sync = AirPlayCfg("airplay_sync", "low") == "sync" ? "" : "-vsync no ";
        string dec = hw ? "-vd d3d11h264dec -vc d3d11convert -vs d3d11videosink " : "-avdec ";
        string sizeCfg = AirPlayCfg("airplay_size", "portrait");
        string size = sizeCfg == "landscape" ? "1920x1080" : (sizeCfg == "portrait720" ? "720x1280" : "1080x1920");
        return dec + sync + "-s " + size + "@" + fps + " -fps " + fps + " -al 0.1 -reset 0";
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
        var proc = Process.Start(psi);
        try { proc.PriorityClass = ProcessPriorityClass.High; } catch { }
        var logLock = new object();
        try
        {
            proc.EnableRaisingEvents = true;
            proc.Exited += delegate
            {
                try { lock (logLock) File.AppendAllText(log, "--- uxplay exited, code=" + proc.ExitCode + " ---\r\n"); } catch { }
            };
        }
        catch { }
        try { File.AppendAllText(log, "--- start " + extraArgs + " ---\r\n"); } catch { }
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try { string line; while ((line = proc.StandardOutput.ReadLine()) != null) lock (logLock) File.AppendAllText(log, line + "\r\n"); } catch { }
        });
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try { string line; while ((line = proc.StandardError.ReadLine()) != null) lock (logLock) File.AppendAllText(log, line + "\r\n"); } catch { }
        });
        System.Threading.Thread.Sleep(4000);
        return AirPlayRunning();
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
            if (!ok && decode != "hw") ok = AirPlayLaunch(AirPlayArgs(false));
        }
        if (ok) return "投屏已启动，手机屏幕镜像选 " + AirPlayName;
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

    static void AirPlayFirewallAllow()
    {
        try
        {
            var psi = new ProcessStartInfo();
            psi.FileName = "netsh.exe";
            psi.Arguments = "advfirewall firewall add rule name=\"MuseHelper UxPlay\" dir=in action=allow program=\"" + UxPlayExe + "\" enable=yes";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (var pr = Process.Start(psi)) pr.WaitForExit(5000);
        }
        catch { }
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

    static void AirPlayOpenFolder()
    {
        try
        {
            Directory.CreateDirectory(UxPlayDir);
            Process.Start("explorer.exe", "\"" + UxPlayDir + "\"");
        }
        catch { }
    }
}
