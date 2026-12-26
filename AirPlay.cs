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
    const string UxPlayDownloadUrl = "https://github.com/FDH2/UxPlay";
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
        return "投屏组件（UxPlay）单独下载，不打包在小助手里。\r\n" +
            "1. 点「打开下载页」到 UxPlay 官方仓库获取 Windows 版组件包；\r\n" +
            "2. 解压后把整个文件夹内容放进 " + UxPlayDir + "（里面要有 uxplay.exe）；\r\n" +
            "3. 回到这里点「启动投屏」，手机控制中心 → 屏幕镜像 → 选 " + AirPlayName + "。\r\n" +
            "手机和电脑要在同一个 Wi-Fi。";
    }

    static string AirPlayStart()
    {
        if (!UxPlayInstalled())
            return "未安装投屏组件。把 UxPlay 组件放进 " + UxPlayDir + " 后再启动（下载：" + UxPlayDownloadUrl + "）";
        if (AirPlayRunning()) return "投屏已在运行（" + AirPlayName + "）";
        var psi = new ProcessStartInfo();
        psi.FileName = UxPlayExe;
        psi.Arguments = "-n " + AirPlayName + " -nh";
        psi.WorkingDirectory = UxPlayDir;
        psi.UseShellExecute = true;
        Process.Start(psi);
        System.Threading.Thread.Sleep(800);
        return AirPlayRunning()
            ? "投屏已启动，手机屏幕镜像选 " + AirPlayName
            : "投屏启动后退出，检查组件 DLL 是否齐全、防火墙是否放行 uxplay.exe";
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
