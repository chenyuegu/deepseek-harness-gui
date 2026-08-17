using System;
using System.IO;
using Xunit;

namespace DeepSeekHarnessTray.Tests
{
    public class AppSettingsTests : IDisposable
    {
        private readonly string _dir;

        public AppSettingsTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "dsh_tray_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            AppSettings.ConfigDirOverride = _dir;
        }

        public void Dispose()
        {
            AppSettings.ConfigDirOverride = null;
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void Defaults_AreCorrect()
        {
            var s = new AppSettings();
            Assert.Equal(3080, s.Port);
            Assert.True(s.StartServiceOnAppLaunch);
            Assert.False(s.AutoLaunch);
        }

        [Fact]
        public void SaveThenLoad_RoundTrips()
        {
            var s = new AppSettings { Port = 4444, StartServiceOnAppLaunch = false, AutoLaunch = true };
            s.Save();
            var loaded = AppSettings.Load();
            Assert.Equal(4444, loaded.Port);
            Assert.False(loaded.StartServiceOnAppLaunch);
            Assert.True(loaded.AutoLaunch);
        }

        [Fact]
        public void CorruptFile_FallsBackToDefaults()
        {
            File.WriteAllText(AppSettings.ConfigPath, "not json {{{");
            var loaded = AppSettings.Load();
            Assert.Equal(3080, loaded.Port);
            Assert.True(loaded.StartServiceOnAppLaunch);
            Assert.False(loaded.AutoLaunch);
        }

        [Fact]
        public void Save_IsAtomic_NoTmpLeft()
        {
            var s = new AppSettings { Port = 5555 };
            s.Save();
            Assert.True(File.Exists(AppSettings.ConfigPath));
            Assert.False(File.Exists(AppSettings.ConfigPath + ".tmp"));
        }

        [Fact]
        public void MissingFile_ReturnsDefaults()
        {
            var loaded = AppSettings.Load();
            Assert.Equal(3080, loaded.Port);
        }
    }
}
