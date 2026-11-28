using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Zhigang
{
    /// <summary>
    /// Zhigang Studio - all-in-one desktop app.
    /// A single process that:
    ///   1. hosts the built-in local server (serves the platform UI + WebDAV bridge) on 127.0.0.1:8766
    ///   2. shows the platform in a WebView2 window
    ///   3. lives in the system tray when the window is closed
    /// Double-clicking the exe again focuses the existing window.
    /// </summary>
    internal static class Program
    {
        const int UiPort = 8766;
        const string DavRoot = "https://dav.jianguoyun.com/dav/";
        const string ResHtml = "index.html";

        static Mutex singleMutex;
        static string html;
        static Form mainForm;
        static WebView2 webView;
        static NotifyIcon tray;
        static Icon appIcon;
        static volatile bool exiting = false;

        [STAThread]
        static void Main()
        {
            bool created;
            singleMutex = new Mutex(true, "Global\\ZhigangStudioSingleInstance", out created);
            if (!created) { FocusExisting(); return; }

            html = LoadHtml();
            var server = new Thread(ServerLoop) { IsBackground = true };
            server.Start();

            ApplicationConfiguration.Initialize();
            BuildForm();
            Application.Run(mainForm);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        static void FocusExisting()
        {
            try
            {
                var ps = Process.GetProcessesByName("ZhigangStudio");
                foreach (var p in ps)
                {
                    if (p.Id == Process.GetCurrentProcess().Id) continue;
                    IntPtr h = p.MainWindowHandle;
                    if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); return; }
                }
                OpenBrowser();
            }
            catch { }
        }

        static string LoadHtml()
        {
            try
            {
                var asm = typeof(Program).Assembly;
                using (var s = asm.GetManifestResourceStream(ResHtml))
                using (var r = new StreamReader(s, Encoding.UTF8))
                    return r.ReadToEnd();
            }
            catch (Exception ex)
            {
                return "<!DOCTYPE html><meta charset='utf-8'><h3 style='font-family:sans-serif'>index.html resource missing: "
                       + Esc(ex.Message) + "</h3>";
            }
        }

        // ---------------- UI ----------------

        static Icon LoadAppIcon()
        {
            try
            {
                var ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ic != null) return ic;
            }
            catch { }
            return null;
        }

        static void BuildForm()
        {
            // 加载应用图标（从 exe 资源读取，失败则回退系统图标）
            appIcon = LoadAppIcon();

            // 适配小屏：窗口不超过当前屏幕工作区（留边距），且不小于最小可用尺寸
            var wa = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Max(1060, Math.Min(1340, wa.Width - 40));
            int h = Math.Max(720, Math.Min(880, wa.Height - 40));
            mainForm = new Form
            {
                Text = "织纲 · 小说大纲创作台",
                Width = w,
                Height = h,
                MinimumSize = new Size(1060, 720),
                StartPosition = FormStartPosition.CenterScreen,
                Icon = appIcon ?? SystemIcons.Application
            };
            webView = new WebView2 { Dock = DockStyle.Fill };
            mainForm.Controls.Add(webView);
            mainForm.Shown += async (s, e) => await InitWebViewAsync();
            mainForm.FormClosing += (s, e) =>
            {
                if (exiting) return;
                e.Cancel = true;
                mainForm.Hide();
            };

            tray = new NotifyIcon
            {
                Icon = appIcon ?? SystemIcons.Application,
                Visible = true,
                Text = "织纲创作台：双击打开窗口，右键退出"
            };
            var menu = new ContextMenuStrip();
            menu.Items.Add("打开织纲", null, (s, e) => ShowMain());
            menu.Items.Add("在浏览器中打开", null, (s, e) => OpenBrowser());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) => ExitApp());
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => ShowMain();
        }

        static void ShowMain()
        {
            mainForm.Show();
            mainForm.WindowState = FormWindowState.Normal;
            mainForm.Activate();
        }

        static void OpenBrowser()
        {
            try { Process.Start(new ProcessStartInfo("http://127.0.0.1:" + UiPort + "/") { UseShellExecute = true }); }
            catch { }
        }

        static void ExitApp()
        {
            exiting = true;
            try { tray.Visible = false; } catch { }
            Application.Exit();
        }

        static async Task InitWebViewAsync()
        {
            try
            {
                string udf = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ZhigangStudio");
                var env = await CoreWebView2Environment.CreateAsync(null, udf);
                await webView.EnsureCoreWebView2Async(env);
                webView.CoreWebView2.Navigate("http://127.0.0.1:" + UiPort + "/");
            }
            catch (Exception ex)
            {
                OpenBrowser();
                try
                {
                    tray.ShowBalloonTip(4000, "织纲", "内置窗口启动失败，已改用浏览器打开。" + ex.Message, ToolTipIcon.Info);
                }
                catch { }
            }
        }

        // ---------------- built-in server: UI + WebDAV bridge ----------------

        class Req { public string Method, Path, Body; }

        static void ServerLoop()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            TcpListener lis;
            try
            {
                lis = new TcpListener(IPAddress.Parse("127.0.0.1"), UiPort);
                lis.Start();
            }
            catch { return; }

            while (true)
            {
                TcpClient cli = null;
                try
                {
                    cli = lis.AcceptTcpClient();
                    NetworkStream s = cli.GetStream();
                    Req req = ReadReq(s);
                    if (req == null) continue;

                    if (req.Method == "OPTIONS") SendPreflight(s);
                    else if (req.Method == "GET" && (req.Path == "/" || req.Path == "/index.html"))
                        SendHtml(s);
                    else if (req.Path == "/ping")
                        SendJson(s, "{\"ok\":true,\"service\":\"zhigang-app\",\"integrated\":true}");
                    else if (req.Path == "/test" || req.Path == "/backup" || req.Path == "/restore" || req.Path == "/list" || req.Path == "/delete")
                        HandleDav(s, req);
                    else
                        SendJson(s, "{\"ok\":false,\"error\":\"unknown path\"}");
                }
                catch { }
                if (cli != null) { try { cli.Close(); } catch { } }
            }
        }

        static void SendHtml(NetworkStream s)
        {
            byte[] b = Encoding.UTF8.GetBytes(html);
            string head = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8" +
                          "\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *" +
                          "\r\nContent-Length: " + b.Length + "\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.UTF8.GetBytes(head);
            s.Write(h, 0, h.Length);
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        static void SendJson(NetworkStream s, string json)
        {
            byte[] b = Encoding.UTF8.GetBytes(json);
            string head = "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8" +
                          "\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: " + b.Length +
                          "\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.UTF8.GetBytes(head);
            s.Write(h, 0, h.Length);
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        static void SendPreflight(NetworkStream s)
        {
            string head = "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *" +
                          "\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS" +
                          "\r\nAccess-Control-Allow-Headers: content-type" +
                          "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.UTF8.GetBytes(head);
            s.Write(h, 0, h.Length);
            s.Flush();
        }

        static Req ReadReq(NetworkStream s)
        {
            var ms = new MemoryStream();
            int t0 = 0, t1 = 0, t2 = 0, t3 = 0, b;
            while (true)
            {
                b = s.ReadByte();
                if (b < 0) return null;
                ms.WriteByte((byte)b);
                t0 = t1; t1 = t2; t2 = t3; t3 = b;
                if (t0 == 13 && t1 == 10 && t2 == 13 && t3 == 10) break;
            }
            string ht = Encoding.UTF8.GetString(ms.ToArray());
            string[] lines = ht.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length < 1) return null;
            string[] p = lines[0].Split(' ');
            if (p.Length < 2) return null;
            int clen = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int idx = lines[i].IndexOf(':');
                if (idx > 0 && lines[i].Substring(0, idx).Trim().ToLower() == "content-length")
                    int.TryParse(lines[i].Substring(idx + 1).Trim(), out clen);
            }
            string body = "";
            if (clen > 0)
            {
                byte[] bb = new byte[clen];
                int off = 0;
                while (off < clen)
                {
                    int r = s.Read(bb, off, clen - off);
                    if (r <= 0) break;
                    off += r;
                }
                body = Encoding.UTF8.GetString(bb);
            }
            return new Req { Method = p[0].ToUpper(), Path = p[1], Body = body };
        }

        static void HandleDav(NetworkStream s, Req req)
        {
            string user = GetJson(req.Body, "user");
            string pass = GetJson(req.Body, "pass");
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
            {
                SendJson(s, "{\"ok\":false,\"error\":\"missing user or pass\"}");
                return;
            }
            string auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
            try
            {
                if (req.Path == "/test")
                {
                    int code = DavReq(DavRoot, "PROPFIND", auth, null);
                    SendJson(s, "{\"ok\":" + ((code >= 200 && code < 300) ? "true" : "false") + ",\"http\":" + code + "}");
                }
                else if (req.Path == "/restore")
                {
                    string path = (GetJson(req.Body, "path") ?? "").TrimStart('/');
                    byte[] data = DavGet(DavRoot + EscapePath(path), auth);
                    SendJson(s, "{\"ok\":true,\"b64\":\"" + Convert.ToBase64String(data) + "\"}");
                }
                else if (req.Path == "/list")
                {
                    // PROPFIND 列目录，供历史版本选择
                    string dir = (GetJson(req.Body, "dir") ?? "").TrimStart('/');
                    byte[] data = DavReqBytes(DavRoot + EscapePath(dir), "PROPFIND", auth, PropFindBody);
                    SendJson(s, ListJson(data));
                }
                else if (req.Path == "/delete")
                {
                    string path = (GetJson(req.Body, "path") ?? "").TrimStart('/');
                    int code = DavReq(DavRoot + EscapePath(path), "DELETE", auth, null);
                    SendJson(s, "{\"ok\":" + ((code >= 200 && code < 300) || code == 404 ? "true" : "false") + ",\"http\":" + code + "}");
                }
                else
                {
                    string path = (GetJson(req.Body, "path") ?? "").TrimStart('/');
                    string b64 = GetJson(req.Body, "b64") ?? "";
                    byte[] bytes = Convert.FromBase64String(b64);
                    // WebDAV PUT does not create parent folders -> MKCOL first (409 fix)
                    EnsureFolders(path, auth);
                    int code = DavReq(DavRoot + EscapePath(path), "PUT", auth, bytes);
                    SendJson(s, "{\"ok\":" + ((code >= 200 && code < 300) ? "true" : "false") + ",\"http\":" + code + "}");
                }
            }
            catch (WebException we)
            {
                int code = -1;
                string hint = "";
                if (we.Response != null)
                {
                    code = (int)((HttpWebResponse)we.Response).StatusCode;
                    if (code == 401) hint = ",\"hint\":\"invalid_credentials\"";
                    if (code == 404) hint = ",\"hint\":\"not_found\"";
                }
                SendJson(s, "{\"ok\":false,\"http\":" + code + ",\"error\":\"webdav http=" + code + "\"" + hint + "}");
            }
            catch (Exception e)
            {
                SendJson(s, "{\"ok\":false,\"error\":\"" + Esc(e.Message) + "\"}");
            }
        }

        static string EscapePath(string path)
        {
            var parts = path.Split('/');
            var sb = new StringBuilder();
            foreach (var p in parts)
            {
                if (sb.Length > 0) sb.Append('/');
                if (p.Length > 0) sb.Append(Uri.EscapeDataString(p));
            }
            return sb.ToString();
        }

        // Create parent collections over WebDAV (MKCOL); ignore "already exists".
        static void EnsureFolders(string path, string auth)
        {
            int idx = path.LastIndexOf('/');
            if (idx <= 0) return;
            string[] parts = path.Substring(0, idx).Split('/');
            string cur = DavRoot;
            foreach (var p in parts)
            {
                if (p.Length == 0) continue;
                cur += Uri.EscapeDataString(p) + "/";
                try { DavReq(cur, "MKCOL", auth, null); }
                catch (WebException we)
                {
                    int code = we.Response != null ? (int)((HttpWebResponse)we.Response).StatusCode : -1;
                    if (code == 405 || code == 301 || code == 302) continue; // already exists
                    if (code == 409) continue; // parent race; next level or PUT will surface real error
                    throw;
                }
            }
        }

        static byte[] DavGet(string url, string auth)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Headers.Add("Authorization", auth);
            req.Timeout = 30000;
            req.ContentLength = 0;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var ms = new MemoryStream())
            {
                var st = resp.GetResponseStream();
                st.CopyTo(ms);
                return ms.ToArray();
            }
        }

        static readonly byte[] PropFindBody = Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<D:propfind xmlns:D=\"DAV:\"><D:prop><D:displayname/><D:getlastmodified/><D:getcontentlength/><D:resourcetype/></D:prop></D:propfind>");

        static byte[] DavReqBytes(string url, string method, string auth, byte[] data)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Headers.Add("Authorization", auth);
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            req.ContentType = "application/xml; charset=utf-8";
            req.Headers.Add("Depth", "1");
            if (data != null)
            {
                req.ContentLength = data.Length;
                using (var rs = req.GetRequestStream()) { rs.Write(data, 0, data.Length); }
            }
            else req.ContentLength = 0;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var ms = new MemoryStream())
            {
                var st = resp.GetResponseStream();
                st.CopyTo(ms);
                return ms.ToArray();
            }
        }

        static string ListJson(byte[] data)
        {
            var sb = new StringBuilder("[");
            try
            {
                var doc = new XmlDocument();
                doc.Load(new MemoryStream(data));
                bool first = true;
                foreach (XmlNode node in doc.GetElementsByTagName("*"))
                {
                    if (node.LocalName != "response") continue;
                    string name = "", mtime = "";
                    long size = 0;
                    bool isCollection = false;
                    foreach (XmlNode ch in node.ChildNodes)
                    {
                        if (ch.LocalName != "propstat") continue;
                        foreach (XmlNode p in ch.ChildNodes)
                        {
                            if (p.LocalName != "prop") continue;
                            foreach (XmlNode q in p.ChildNodes)
                            {
                                if (q.LocalName == "displayname") name = q.InnerText;
                                else if (q.LocalName == "getlastmodified") mtime = q.InnerText;
                                else if (q.LocalName == "getcontentlength") long.TryParse(q.InnerText, out size);
                                else if (q.LocalName == "resourcetype" && q.HasChildNodes) isCollection = true;
                            }
                        }
                    }
                    name = Uri.UnescapeDataString(name);
                    if (isCollection || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!first) sb.Append(",");
                    first = false;
                    sb.Append("{\"name\":\"").Append(Esc(name))
                      .Append("\",\"mtime\":\"").Append(Esc(mtime))
                      .Append("\",\"size\":").Append(size).Append("}");
                }
            }
            catch { }
            sb.Append("]");
            return "{\"ok\":true,\"files\":" + sb.ToString() + "}";
        }

        static int DavReq(string url, string method, string auth, byte[] data)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Headers.Add("Authorization", auth);
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            if (data != null)
            {
                req.ContentType = "application/json; charset=utf-8";
                req.ContentLength = data.Length;
                using (var rs = req.GetRequestStream()) { rs.Write(data, 0, data.Length); }
            }
            else req.ContentLength = 0;
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                return (int)resp.StatusCode;
            }
        }

        static string GetJson(string body, string key)
        {
            if (body == null) return null;
            string pat = "\"" + key + "\":\"";
            int i = body.IndexOf(pat);
            if (i < 0) return null;
            i += pat.Length;
            var sb = new StringBuilder();
            while (i < body.Length)
            {
                char c = body[i];
                if (c == '\\' && i + 1 < body.Length) { sb.Append(body[i + 1]); i += 2; continue; }
                if (c == '"') break;
                sb.Append(c); i++;
            }
            return sb.ToString();
        }

        static string Esc(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
