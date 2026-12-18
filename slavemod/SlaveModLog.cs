using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace SlaveSystemPlus
{
    /// <summary>
    /// Lightweight diagnostic logger. Writes beside the installed module files
    /// so logs are easy to find and are not lost with the game's temporary logs.
    /// </summary>
    internal static class SlaveModLog
    {
        private static readonly object Sync = new object();
        private static string _path;
        private static bool _started;
        private static bool _enabled;

        // رسائل الإقلاع (قبل تفعيل اللوق من MCM) تُخزَّن هنا وتُفرَّغ
        // لحظة التفعيل، حتى لا تضيع حالة تثبيت الفلاتر مثلاً.
        private static readonly System.Collections.Generic.List<string>
            EarlyBuffer =
                new System.Collections.Generic.List<string>();
        private const int EarlyBufferCapacity = 200;

        internal static string LogPath
        {
            get
            {
                if (string.IsNullOrEmpty(_path))
                    _path = ResolveLogPath();
                return _path;
            }
        }

        internal static void Start()
        {
            if (_started)
                return;

            _started = true;
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                Exception exception = args.ExceptionObject as Exception;
                Exception("FATAL UnhandledException", exception ??
                    new Exception(Convert.ToString(args.ExceptionObject) +
                                  " | terminating=" + args.IsTerminating));
            };
        }

        internal static void OnSettingChanged(bool enabled)
        {
            if (enabled == _enabled)
                return;

            _enabled = enabled;
            if (enabled)
            {
                Write("===== SlaveSystemPlus diagnostic session started (build 2026-12-18a) =====");
                Write("Log file: " + LogPath);
                Write("Detailed diagnostic logging enabled from MCM.");
                FlushEarlyBuffer();
            }
            else
            {
                Write("Detailed diagnostic logging disabled from MCM.");
            }
        }

        internal static void Enter(string function)
        {
            Write("ENTER " + function);
        }

        internal static void Checkpoint(string function, string details)
        {
            Write("STEP " + function + " | " + details);
        }

        internal static void Exception(string function, Exception exception)
        {
            Write("EXCEPTION " + function + " | " + (exception == null ? "<null>" : exception.ToString()));
        }

        internal static void Write(string message)
        {
            if (!_enabled)
            {
                BufferEarly(message);
                return;
            }

            try
            {
                lock (Sync)
                {
                    string folder = Path.GetDirectoryName(LogPath);
                    if (!string.IsNullOrEmpty(folder))
                        Directory.CreateDirectory(folder);

                    using (StreamWriter writer = new StreamWriter(LogPath, true, new UTF8Encoding(false)))
                    {
                        writer.WriteLine(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                                         "Z [T" + System.Threading.Thread.CurrentThread.ManagedThreadId + "] " +
                                         message);
                    }
                }
            }
            catch
            {
                // Never allow disk/logging errors to change game behavior.
            }
        }

        private static void BufferEarly(string message)
        {
            try
            {
                lock (Sync)
                {
                    if (EarlyBuffer.Count >= EarlyBufferCapacity)
                        EarlyBuffer.RemoveAt(0);

                    EarlyBuffer.Add(message);
                }
            }
            catch
            {
            }
        }

        private static void FlushEarlyBuffer()
        {
            try
            {
                System.Collections.Generic.List<string> pending;

                lock (Sync)
                {
                    if (EarlyBuffer.Count == 0)
                        return;

                    pending =
                        new System.Collections.Generic.List<string>(
                            EarlyBuffer);
                    EarlyBuffer.Clear();
                }

                foreach (string line in pending)
                    Write("[early] " + line);
            }
            catch
            {
            }
        }

        private static string ResolveLogPath()
        {
            try
            {
                string assemblyPath = Assembly.GetExecutingAssembly().Location;
                DirectoryInfo root = new DirectoryInfo(Path.GetDirectoryName(assemblyPath));
                // DLL layout: <module>/bin/Win64_Shipping_Client/<mod>.dll
                if (root != null && root.Parent != null && root.Parent.Parent != null)
                    return Path.Combine(root.Parent.Parent.FullName, "SlaveSystemPlus_Debug.log");
            }
            catch
            {
            }

            return Path.Combine(Path.GetTempPath(), "SlaveSystemPlus_Debug.log");
        }
    }
}
