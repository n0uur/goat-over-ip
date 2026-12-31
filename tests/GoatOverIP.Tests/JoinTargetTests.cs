using GoatOverIP.Core.Net;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class JoinTargetTests
    {
        [Theory]
        [InlineData("192.168.1.5", "192.168.1.5", 7777)]
        [InlineData("  100.64.0.7:17471 ", "100.64.0.7", 17471)]
        [InlineData("my-pc.local:80", "my-pc.local", 80)]
        [InlineData("fe80::1", "fe80::1", 7777)]
        [InlineData("[fe80::1]:99", "fe80::1", 99)]
        [InlineData("[::1]", "::1", 7777)]
        public void Address_IsRead(string text, string host, int port)
        {
            Assert.True(JoinTarget.TryParseAddress(text, 7777, out string foundHost, out int foundPort));
            Assert.Equal(host, foundHost);
            Assert.Equal(port, foundPort);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("  ")]
        [InlineData(":7777")]
        [InlineData("1.2.3.4:")]
        [InlineData("1.2.3.4:0")]
        [InlineData("1.2.3.4:70000")]
        [InlineData("1.2.3.4:abc")]
        [InlineData("1.2.3.4 5")]
        [InlineData("http://1.2.3.4")]
        [InlineData("[::1")]
        [InlineData("[::1]7777")]
        public void Address_IsRefused(string text) => Assert.False(JoinTarget.TryParseAddress(text, 7777, out _, out _));

        [Theory]
        [InlineData(" 109775241234567890\n", "109775241234567890")]
        [InlineData("12345", null)]
        [InlineData("hello there, my friend", null)]
        [InlineData("99999999999999999999", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void LobbyCode_IsRecognised(string text, string code)
        {
            Assert.Equal(code != null, JoinTarget.TryParseLobbyCode(text, out string found));
            Assert.Equal(code, found);
        }
    }
}
