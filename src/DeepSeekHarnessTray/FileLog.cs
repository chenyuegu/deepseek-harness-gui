using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DeepSeekHarnessTray
{
    /// <summary>
    /// 日志分流：app 日志 → logs/app/yyyy-MM-dd.log；dsh 输出 → logs/runtime/{stdout,stderr}.log
    /// （&gt;10MB 轮转 .old）；500 行环形缓冲供主窗口补发。
    /// </summary>
    public sealed class FileLog : ILog, IDisposable
    {
        public static FileLog Instance { get; private set; }

        public const int RingCapacity = 500;
        private const long MaxRuntimeLogBytes = 10L * 1024 * 1024;

        private readonly object _sync = new object();
        private readonly object _runtimeSync = new object();
        private readonly string _appDir;
        private readonly string _runtimeDir;
        private readonly LinkedList<string> _ring = new LinkedList<string>();
        private StreamWriter _stdoutWriter;
        private StreamWriter _stderrWriter;

        public event Action<string> LineAppended;

        public FileLog(string rootDir)
        {
            Instance = this;
            _appDir = Path.Combine(rootDir, "logs", "app");
            _runtimeDir = Path.Combine(rootDir, "logs", "runtime");
            Directory.CreateDirectory(_appDir);
            Directory.CreateDirectory(_runtimeDir);
            _stdoutWriter = OpenRotatingWriter("stdout.log", _runtimeDir);
            _stderrWriter = OpenRotatingWriter("stderr.log", _runtimeDir);
        }

        private static StreamWriter OpenRotatingWriter(string name, string dir)
        {
            string path = Path.Combine(dir, name);
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxRuntimeLogBytes)
                {
                    File.Copy(path, path + ".old", true);
                    File.Delete(path);
                }
            }
            catch
            {
            }
            return new StreamWriter(path, true, new UTF8Encoding(false)) { AutoFlush = true };
        }

        public string AppLogPath
        {
            get { return Path.Combine(_appDir, DateTime.Now.ToString("yyyy-MM-dd") + ".log"); }
        }

        public void App(string message)
        {
            Append(DateTime.Now, message, true);
        }

        public void Runtime(string line, bool isError)
        {
            lock (_runtimeSync)
            {
                try
                {
                    if (isError) CheckRotate(ref _stderrWriter, "stderr.log");
                    else CheckRotate(ref _stdoutWriter, "stdout.log");
                    StreamWriter w = isError ? _stderrWriter : _stdoutWriter;
                    w.WriteLine(line);
                }
                catch
                {
                }
            }
            Append(DateTime.Now, line, false);
        }

        public void RuntimeSection()
        {
            string sep = "===== start " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " =====";
            lock (_runtimeSync)
            {
                try
                {
                    CheckRotate(ref _stdoutWriter, "stdout.log");
                    CheckRotate(ref _stderrWriter, "stderr.log");
                    _stdoutWriter.WriteLine(sep);
                    _stderrWriter.WriteLine(sep);
                }
                catch
                {
                }
            }
            Append(DateTime.Now, sep, false);
        }

        /// <summary>写入时按尺寸轮转（M7：长会话内 runtime 日志有上限）。</summary>
        private void CheckRotate(ref StreamWriter writer, string name)
        {
            try
            {
                if (writer.BaseStream.Length > MaxRuntimeLogBytes)
                {
                    string path = Path.Combine(_runtimeDir, name);
                    writer.Dispose();
                    File.Copy(path, path + ".old", true);
                    File.Delete(path);
                    writer = new StreamWriter(path, true, new UTF8Encoding(false)) { AutoFlush = true };
                }
            }
            catch
            {
            }
        }

        public IList<string> RingSnapshot()
        {
            lock (_sync)
            {
                return new List<string>(_ring);
            }
        }

        private void Append(DateTime when, string line, bool toAppLog)
        {
            string entry = string.Format("[{0:HH:mm:ss}] {1}", when, line);
            lock (_sync)
            {
                _ring.AddLast(entry);
                while (_ring.Count > RingCapacity) _ring.RemoveFirst();
            }
            if (toAppLog)
            {
                try { File.AppendAllText(AppLogPath, entry + Environment.NewLine); }
                catch { }
            }
            Action<string> handler = LineAppended;
            if (handler != null) handler(entry);
        }

        public void Dispose()
        {
            Instance = null;
            try { _stdoutWriter.Dispose(); } catch { }
            try { _stderrWriter.Dispose(); } catch { }
        }
    }
}
