using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using Microsoft.Win32;

namespace DeepSeekHarnessTray
{
    [DataContract]
    public sealed class AppSettings
    {
        [DataMember] public int Port { get; set; }
        [DataMember] public bool StartServiceOnAppLaunch { get; set; }
        [DataMember] public bool AutoLaunch { get; set; }

        public AppSettings()
        {
            Port = 3080;
            StartServiceOnAppLaunch = true;
            AutoLaunch = false;
        }

        /// <summary>测试注入用（InternalsVisibleTo）。</summary>
        internal static string ConfigDirOverride { get; set; }

        public static string ConfigDir
        {
            get
            {
                if (!string.IsNullOrEmpty(ConfigDirOverride)) return ConfigDirOverride;
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "DeepSeekHarnessTray");
            }
        }

        public static string ConfigPath { get { return Path.Combine(ConfigDir, "config.json"); } }

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return new AppSettings();
                using (FileStream fs = File.OpenRead(ConfigPath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    return (AppSettings)serializer.ReadObject(fs);
                }
            }
            catch
            {
                return new AppSettings(); // 损坏 → 默认值
            }
        }

        /// <summary>tmp 写入 + File.Replace 原子替换（NTFS 同卷 rename）。</summary>
        public void Save()
        {
            Directory.CreateDirectory(ConfigDir);
            string tmp = ConfigPath + ".tmp";
            using (FileStream fs = File.Create(tmp))
            {
                var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                serializer.WriteObject(fs, this);
                fs.Flush();
            }
            if (File.Exists(ConfigPath)) File.Replace(tmp, ConfigPath, null);
            else File.Move(tmp, ConfigPath);
        }
    }

    /// <summary>开机自启（HKCU Run）与自启校准。</summary>
    public static class AutoLaunch
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "DeepSeekHarnessTray";

        public static string GetValue()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                {
                    if (key == null) return null;
                    return key.GetValue(ValueName) as string;
                }
            }
            catch
            {
                return null;
            }
        }

        public static bool IsEnabled() { return GetValue() != null; }

        public static void Set(bool enabled, string exePath)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (enabled) key.SetValue(ValueName, "\"" + exePath + "\" --hidden");
                    else key.DeleteValue(ValueName, false);
                }
            }
            catch
            {
            }
        }

        /// <summary>exe 移动后自启失效 → 启动时校准重写。</summary>
        public static void Calibrate(string exePath)
        {
            string current = "\"" + exePath + "\" --hidden";
            string stored = GetValue();
            if (stored != null && !string.Equals(stored, current, StringComparison.OrdinalIgnoreCase))
            {
                Set(true, exePath);
            }
        }
    }
}
