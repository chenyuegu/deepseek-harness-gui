using Xunit;

namespace DeepSeekHarnessTray.Tests
{
    public class DshContractTests
    {
        [Fact]
        public void Banner_StandardLine_Parses()
        {
            int port;
            Assert.True(DshContract.TryParseBanner("dsh web: http://127.0.0.1:3080", out port));
            Assert.Equal(3080, port);
        }

        [Fact]
        public void Banner_DynamicPort_Parses()
        {
            int port;
            Assert.True(DshContract.TryParseBanner("dsh web: http://127.0.0.1:4567", out port));
            Assert.Equal(4567, port);
        }

        [Fact]
        public void Banner_LanSuffix_StillParsesPrefix()
        {
            int port;
            Assert.True(DshContract.TryParseBanner("dsh web: http://127.0.0.1:4567 (LAN: http://192.168.1.5:4567)", out port));
            Assert.Equal(4567, port);
        }

        [Fact]
        public void Banner_NoBannerLine_Fails()
        {
            int port;
            Assert.False(DshContract.TryParseBanner("npm notice created a lockfile", out port));
        }

        [Fact]
        public void Banner_OtherUrl_NotHijacked()
        {
            int port;
            Assert.False(DshContract.TryParseBanner("dsh web: http://evil.example.com:9999", out port));
            Assert.False(DshContract.TryParseBanner("http://127.0.0.1:3080 plain", out port));
        }

        [Fact]
        public void BuildCmdLine_ContainsContract()
        {
            string cmd = DshContract.BuildCmdLine(@"C:\npx.cmd", 3091);
            Assert.Contains("\"C:\\npx.cmd\"", cmd);
            Assert.Contains("--yes", cmd);
            Assert.Contains("--prefer-offline", cmd);
            Assert.Contains("@deepseek-ai/dsh", cmd);
            Assert.Contains("web --host 127.0.0.1 --port 3091", cmd);
        }

        [Fact]
        public void BuildVersionCmdLine_ContainsFlags()
        {
            string cmd = DshContract.BuildVersionCmdLine(@"C:\npx.cmd");
            Assert.Contains("--version", cmd);
            Assert.Contains("@deepseek-ai/dsh", cmd);
        }

        [Fact]
        public void ParseVersion_ExtractsSemver()
        {
            Assert.Equal("0.1.0-rc.7", DshContract.ParseVersion("0.1.0-rc.7\r\n"));
            Assert.Equal("v1.2.3", DshContract.ParseVersion("v1.2.3"));
            Assert.Null(DshContract.ParseVersion(""));
            Assert.Null(DshContract.ParseVersion(null));
        }
    }
}
