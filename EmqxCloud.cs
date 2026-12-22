using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

// Muse小助手 · EMQX Cloud Serverless 自动部署（Platform API）
// 所有 Platform API 请求都以用户填写的「API 基础地址」为前缀，末尾斜杠会自动去掉。
partial class MuseHelper
{
    const string EmqxDefaultApiBase = "https://cloud-intl.emqx.com/public_api/v1";

    static string EmqxNormalizeBase(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) s = EmqxDefaultApiBase;
        while (s.EndsWith("/")) s = s.Substring(0, s.Length - 1);
        return s;
    }

    static string EmqxUrl(string baseUrl, string path)
    {
        return EmqxNormalizeBase(baseUrl) + "/" + (path ?? "").TrimStart('/');
    }

    static MqttConfig EmqxCloneConfig(MqttConfig c)
    {
        MqttConfig n = new MqttConfig();
        n.Enabled = c.Enabled; n.Broker = c.Broker; n.Port = c.Port; n.Tls = c.Tls;
        n.Username = c.Username; n.Password = c.Password; n.Topic = c.Topic; n.Key = c.Key;
        n.Channel = c.Channel;
        n.PublicBroker = c.PublicBroker; n.PublicPort = c.PublicPort; n.PublicTls = c.PublicTls;
        n.PublicUsername = c.PublicUsername; n.PublicPassword = c.PublicPassword;
        n.EmqxBroker = c.EmqxBroker; n.EmqxPort = c.EmqxPort; n.EmqxTls = c.EmqxTls;
        n.EmqxUsername = c.EmqxUsername; n.EmqxPassword = c.EmqxPassword;
        n.EmqxApiBase = c.EmqxApiBase; n.EmqxApiKey = c.EmqxApiKey; n.EmqxApiSecret = c.EmqxApiSecret;
        n.EmqxDeploymentId = c.EmqxDeploymentId; n.EmqxProjectId = c.EmqxProjectId;
        n.EmqxPlatform = c.EmqxPlatform; n.EmqxRegion = c.EmqxRegion;
        return n;
    }

    static string EmqxTruncate(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > max ? s.Substring(0, max) + "…" : s;
    }

    static string EmqxJsonGet(Dictionary<string, object> d, string key)
    {
        object v;
        if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
        return "";
    }

    static string EmqxErrorMessage(int status, string body)
    {
        string msg = "";
        try
        {
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 4 * 1024 * 1024;
            var d = ser.DeserializeObject(body) as Dictionary<string, object>;
            if (d != null)
            {
                msg = EmqxJsonGet(d, "message");
                if (msg.Length == 0) msg = EmqxJsonGet(d, "error");
                if (msg.Length == 0) msg = EmqxJsonGet(d, "msg");
                if (msg.Length == 0) msg = EmqxJsonGet(d, "detail");
            }
        }
        catch { }
        if (msg.Length == 0) msg = EmqxTruncate(body, 180);
        if (status == 401)
            return "认证失败（401）：API Key/Secret 不正确，或 API 基础地址与账号区域不匹配（国际站与国内站域名不同）。";
        if (status == 403)
            return "权限不足（403）：Platform API Key 需要 Deployment 管理权限和目标项目的访问权限。";
        if (status == 429)
            return "请求过于频繁或已达到创建上限（429），请稍后再试。";
        if (status == -1) return "网络请求失败：" + msg;
        return "EMQX API 返回 HTTP " + status + (msg.Length > 0 ? "：" + msg : "");
    }

    // 返回响应体；status=-1 表示网络层失败。errText 为可直接给用户看的错误说明。
    static string EmqxRequest(string method, string url, string apiKey, string apiSecret, string jsonBody, out int status, out string errText)
    {
        status = -1;
        errText = "";
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Accept = "application/json";
            req.UserAgent = "MuseHelper/" + Version;
            req.Timeout = 20000;
            req.ReadWriteTimeout = 20000;
            req.Headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes((apiKey ?? "") + ":" + (apiSecret ?? "")));
            if (jsonBody != null)
            {
                req.ContentType = "application/json";
                byte[] data = Encoding.UTF8.GetBytes(jsonBody);
                req.ContentLength = data.Length;
                using (Stream rs = req.GetRequestStream()) rs.Write(data, 0, data.Length);
            }
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                status = (int)resp.StatusCode;
                return sr.ReadToEnd();
            }
        }
        catch (WebException we)
        {
            HttpWebResponse hr = we.Response as HttpWebResponse;
            if (hr != null)
            {
                try
                {
                    status = (int)hr.StatusCode;
                    using (StreamReader sr = new StreamReader(hr.GetResponseStream(), Encoding.UTF8))
                    {
                        string rb = sr.ReadToEnd();
                        errText = EmqxErrorMessage(status, rb);
                        return rb;
                    }
                }
                catch { }
                finally { try { hr.Close(); } catch { } }
            }
            status = -1;
            errText = EmqxErrorMessage(-1, we.Message);
            return "";
        }
        catch (Exception ex)
        {
            status = -1;
            errText = EmqxErrorMessage(-1, ex.Message);
            return "";
        }
    }

    // 一键：验证 Key -> 查项目 -> 复用/创建 Serverless 部署 -> 轮询到 running -> 取连接地址。
    // 成功时返回新的配置对象（不直接改调用方的 cfg，避免后台线程与 UI 竞争）。
    static bool EmqxProvision(string apiBase, string apiKey, string apiSecret, string platform, string region,
        MqttConfig current, Action<string, Color> progress, Func<bool> confirmCreate,
        out MqttConfig result, out string message)
    {
        result = current;
        message = "";
        string baseUrl = EmqxNormalizeBase(apiBase);
        Uri uri;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out uri) || uri.Scheme != "https")
        {
            message = "API 基础地址不合法：只接受 https:// 开头的完整地址（http 会明文传 API 密钥）。";
            progress(message, UiTheme.Danger);
            return false;
        }
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(apiSecret))
        {
            message = "请先填写 Platform API Key 和 API Secret。";
            progress(message, UiTheme.Warning);
            return false;
        }

        JavaScriptSerializer ser = new JavaScriptSerializer();
        ser.MaxJsonLength = 16 * 1024 * 1024;
        int status;
        string err;

        progress("正在验证 Platform API Key…", UiTheme.Info);
        string body = EmqxRequest("GET", EmqxUrl(baseUrl, "projects"), apiKey, apiSecret, null, out status, out err);
        if (status != 200)
        {
            message = err;
            progress(message, UiTheme.Danger);
            return false;
        }

        string projectId = "";
        try
        {
            object[] arr = ser.DeserializeObject(body) as object[];
            if (arr != null)
            {
                foreach (object o in arr)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string pid = EmqxJsonGet(d, "projectID");
                    if (pid == "default") { projectId = pid; break; }
                    if (projectId.Length == 0) projectId = pid;
                }
            }
        }
        catch { }
        if (projectId.Length == 0)
        {
            message = "没有找到可用的项目（Project），请先在 EMQX Cloud 控制台创建项目。";
            progress(message, UiTheme.Danger);
            return false;
        }

        progress("正在查询已有 Serverless 部署…", UiTheme.Info);
        body = EmqxRequest("GET", EmqxUrl(baseUrl, "deployments"), apiKey, apiSecret, null, out status, out err);
        if (status != 200)
        {
            message = err;
            progress(message, UiTheme.Danger);
            return false;
        }

        string deploymentId = "";
        string depStatus = "";
        bool found = false;
        try
        {
            object[] arr = ser.DeserializeObject(body) as object[];
            if (arr != null)
            {
                foreach (object o in arr)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    if (EmqxJsonGet(d, "deploymentType") != "serverless") continue;
                    string id = EmqxJsonGet(d, "deploymentID");
                    if (id.Length == 0) continue;
                    string st = EmqxJsonGet(d, "status");
                    if (!found || st == "running")
                    {
                        found = true; deploymentId = id; depStatus = st;
                        if (st == "running") break;
                    }
                }
            }
        }
        catch { }
        bool created = false;
        if (found && depStatus == "stopped")
        {
            message = "找到 Serverless 部署 " + deploymentId + "，但它处于 stopped（长期无连接会被系统暂停），请到 EMQX Cloud 控制台手动启动后再试。";
            progress(message, UiTheme.Danger);
            return false;
        }
        if (!found)
        {
            if (confirmCreate != null && !confirmCreate())
            {
                message = "已取消创建部署。";
                progress(message, UiTheme.Warning);
                return false;
            }
            progress("正在创建 Serverless 部署…", UiTheme.Info);
            var req = new Dictionary<string, object>();
            req["platform"] = string.IsNullOrEmpty(platform) ? "aws" : platform.Trim();
            req["region"] = string.IsNullOrEmpty(region) ? "us-east-1" : region.Trim();
            req["connections"] = 1000;
            req["tps"] = 1000;
            req["deploymentType"] = "serverless";
            req["deploymentVersion"] = "v5";
            req["projectID"] = projectId;
            req["freeTrial"] = false;
            body = EmqxRequest("POST", EmqxUrl(baseUrl, "deployments"), apiKey, apiSecret, ser.Serialize(req), out status, out err);
            if (status != 201 && status != 200)
            {
                message = err;
                progress(message, UiTheme.Danger);
                return false;
            }
            try
            {
                var d = ser.DeserializeObject(body) as Dictionary<string, object>;
                deploymentId = EmqxJsonGet(d, "deploymentID");
                depStatus = EmqxJsonGet(d, "status");
            }
            catch { }
            if (deploymentId.Length == 0)
            {
                message = "创建请求已返回，但没有拿到 deploymentID：" + EmqxTruncate(body, 160);
                progress(message, UiTheme.Danger);
                return false;
            }
            created = true;
        }

        string broker = "";
        int port = 8883;
        bool tls = true;
        bool ready = false;
        // 列表/详情接口限流 60 次/小时，轮询间隔至少 60 秒；新建最多等约 10 分钟。
        int maxTries = created ? 10 : (depStatus == "running" ? 1 : 5);
        for (int i = 0; i < maxTries; i++)
        {
            body = EmqxRequest("GET", EmqxUrl(baseUrl, "deployments/" + Uri.EscapeDataString(deploymentId)), apiKey, apiSecret, null, out status, out err);
            if (status != 200)
            {
                message = err;
                progress(message, UiTheme.Danger);
                return false;
            }
            depStatus = "";
            broker = "";
            try
            {
                var d = ser.DeserializeObject(body) as Dictionary<string, object>;
                depStatus = EmqxJsonGet(d, "status");
                object connObj;
                var conn = (d != null && d.TryGetValue("connection", out connObj)) ? connObj as Dictionary<string, object> : null;
                if (conn != null)
                {
                    broker = EmqxJsonGet(conn, "address");
                    object portsObj;
                    object[] ports = conn.TryGetValue("ports", out portsObj) ? portsObj as object[] : null;
                    if (ports != null)
                    {
                        int mqttPort = 0;
                        bool mqttTls = false;
                        foreach (object po in ports)
                        {
                            var pd = po as Dictionary<string, object>;
                            if (pd == null) continue;
                            string proto = EmqxJsonGet(pd, "protocol");
                            string pst = EmqxJsonGet(pd, "status");
                            if (pst.Length > 0 && pst != "running") continue;
                            int pnum = 0;
                            object pv;
                            if (pd.TryGetValue("port", out pv) && pv != null) int.TryParse(pv.ToString(), out pnum);
                            if (pnum <= 0) continue;
                            if (proto == "mqtts" || proto == "tls")
                            {
                                mqttPort = pnum; mqttTls = true; break;
                            }
                            if (proto == "mqtt" && mqttPort == 0)
                            {
                                mqttPort = pnum; mqttTls = false;
                            }
                        }
                        if (mqttPort > 0) { port = mqttPort; tls = mqttTls; }
                    }
                }
            }
            catch { }
            if (depStatus == "running" && broker.Length > 0) { ready = true; break; }
            if (depStatus == "stopped")
            {
                message = "部署 " + deploymentId + " 已停止，请到 EMQX Cloud 控制台手动启动后再试。";
                progress(message, UiTheme.Danger);
                return false;
            }
            progress("部署 " + deploymentId + " 状态：" + (depStatus.Length > 0 ? depStatus : "pending") + "，60 秒后再次查询…", UiTheme.Info);
            if (i + 1 < maxTries) Thread.Sleep(60000);
        }
        if (!ready)
        {
            message = "部署 " + deploymentId + " 尚未就绪（" + (depStatus.Length > 0 ? depStatus : "unknown") + "），稍后再点按钮会复用该部署。";
            progress(message, UiTheme.Warning);
            return false;
        }

        MqttConfig n = EmqxCloneConfig(current);
        n.Channel = "emqx";
        n.EmqxBroker = broker; n.EmqxPort = port; n.EmqxTls = tls;
        n.EmqxDeploymentId = deploymentId; n.EmqxProjectId = projectId;
        n.EmqxApiBase = baseUrl; n.EmqxApiKey = apiKey; n.EmqxApiSecret = apiSecret;
        if (!string.IsNullOrEmpty(platform)) n.EmqxPlatform = platform.Trim();
        if (!string.IsNullOrEmpty(region)) n.EmqxRegion = region.Trim();
        n.Enabled = true;
        n.Broker = broker; n.Port = port; n.Tls = tls;
        n.Username = n.EmqxUsername; n.Password = n.EmqxPassword;
        result = n;
        message = "部署 " + deploymentId + " 已就绪，连接信息已自动填入下方。";
        progress(message, Color.FromArgb(22, 130, 84));
        return true;
    }
}
