using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Diagnostics;
using System.Xml;

// ============================================================
// Zhigang Cloud Bridge (CloudBridge.exe)
// Invisible localhost relay: receives backups from the Zhigang
// novel-outlinstudio web page and forwards them to Nutstore
// (jianguoyun) WebDAV using an app password.
//   - binds to 127.0.0.1:8765 only (no other PC can reach it)
//   - no window (compiled as winexe)
//   - double-click to start; double-click again to stop
// ============================================================

class CloudBridge
{
    const int Port = 8765;
    const string DavRoot = "https://dav.jianguoyun.com/dav/";

    static string Dir, LogFile, PidFile;

    static void Log(string msg)
    {
        try { File.AppendAllText(LogFile, DateTime.Now.ToString("o") + " " + msg + "\r\n"); }
        catch { }
    }

    class Req { public string Method, Path, Body; }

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
                      "\r\nAccess-Control-Allow-Methods: POST, GET, OPTIONS" +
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
        req.Headers.Add("Depth", "1");
        req.Timeout = 30000;
        req.ReadWriteTimeout = 30000;
        req.ContentType = "application/xml; charset=utf-8";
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

    // Minimal extractor for simple string fields (user/pass/path/b64).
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

    static void Main()
    {
        Dir = AppDomain.CurrentDomain.BaseDirectory;
        LogFile = Path.Combine(Dir, "bridge.log");
        PidFile = Path.Combine(Dir, "bridge.pid");

        // Toggle: if an instance is already running, stop it and exit.
        if (File.Exists(PidFile))
        {
            try
            {
                int oldPid = int.Parse(File.ReadAllText(PidFile).Trim());
                Process proc = Process.GetProcessById(oldPid);
                if (proc.ProcessName.IndexOf("CloudBridge", StringComparison.OrdinalIgnoreCase) >= 0)
                    proc.Kill();
                try { File.Delete(PidFile); } catch { }
                return;
            }
            catch { try { File.Delete(PidFile); } catch { } }
        }

        try { File.WriteAllText(PidFile, Process.GetCurrentProcess().Id.ToString()); }
        catch { }
        Log("bridge starting, pid=" + Process.GetCurrentProcess().Id);
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;

        TcpListener lis;
        try
        {
            lis = new TcpListener(IPAddress.Parse("127.0.0.1"), Port);
            lis.Start();
        }
        catch (Exception e)
        {
            Log("listen failed on port " + Port + ": " + e.Message);
            return;
        }
        Log("listening on 127.0.0.1:" + Port);

        while (true)
        {
            TcpClient cli = null;
            try
            {
                cli = lis.AcceptTcpClient();
                NetworkStream s = cli.GetStream();
                Req req = ReadReq(s);
                if (req != null)
                {
                    if (req.Method == "OPTIONS") SendPreflight(s);
                    else if (req.Path == "/ping")
                        SendJson(s, "{\"ok\":true,\"service\":\"zhigang-cloud-bridge\"}");
                    else if (req.Path == "/test" || req.Path == "/backup" || req.Path == "/restore" || req.Path == "/list" || req.Path == "/delete")
                    {
                        string user = GetJson(req.Body, "user");
                        string pass = GetJson(req.Body, "pass");
                        if (user == null || user == "" || pass == null || pass == "")
                            SendJson(s, "{\"ok\":false,\"error\":\"missing user or pass\"}");
                        else
                        {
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
                                    Log("restore ok size=" + data.Length + " path=" + path);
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
                                    Log("delete http=" + code + " path=" + path);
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
                                    Log("backup ok http=" + code + " size=" + bytes.Length + " path=" + path);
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
                                Log("webdav error http=" + code + " status=" + we.Status);
                                SendJson(s, "{\"ok\":false,\"http\":" + code + ",\"error\":\"webdav http=" + code + "\"" + hint + "}");
                            }
                            catch (Exception e)
                            {
                                SendJson(s, "{\"ok\":false,\"error\":\"" + Esc(e.Message) + "\"}");
                            }
                        }
                    }
                    else SendJson(s, "{\"ok\":false,\"error\":\"unknown path\"}");
                }
            }
            catch (Exception e)
            {
                Log("request error: " + e.Message);
            }
            if (cli != null) { try { cli.Close(); } catch { } }
        }
    }
}
