using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace DeepSeekHarnessTray
{
    public interface IServiceProbe
    {
        /// <summary>GET 200（2s 超时），200–399 视为健康。</summary>
        bool HttpOk(string url);

        /// <summary>端口空闲返回 null；被占用返回占用进程 PID（未知则 -1）。</summary>
        int? PortOwnerPid(int port);
    }

    public sealed class ServiceProbe : IServiceProbe
    {
        private static readonly HttpClient Client = new HttpClient();

        static ServiceProbe()
        {
            Client.Timeout = TimeSpan.FromSeconds(2);
        }

        public bool HttpOk(string url)
        {
            try
            {
                using (HttpResponseMessage resp = Client.GetAsync(url).GetAwaiter().GetResult())
                {
                    int code = (int)resp.StatusCode;
                    return code >= 200 && code < 400;
                }
            }
            catch
            {
                return false;
            }
        }

        public int? PortOwnerPid(int port)
        {
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return null;
            }
            catch (SocketException)
            {
                // 占用
            }
            finally
            {
                if (listener != null)
                {
                    try { listener.Stop(); }
                    catch { }
                }
            }
            try
            {
                var psi = new ProcessStartInfo("netstat.exe", "-ano")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                };
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    string pattern = @"TCP\s+[^\s]+:" + port.ToString() + @"\s+\S+\s+LISTENING\s+(\d+)";
                    Match m = Regex.Match(output, pattern, RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        int pid;
                        if (int.TryParse(m.Groups[1].Value, out pid)) return pid;
                    }
                    return -1;
                }
            }
            catch
            {
                return -1;
            }
        }
    }
}
