using SRAAS.Api.Services;

namespace SRAAS.Tests.Unit;

public class WhatsAppSyncDedupTests
{
    [Theory]
    [InlineData("DISTRICT RIVALS LAN G-2 (2 messages)", "DISTRICT RIVALS LAN G-2")]
    [InlineData("DISTRICT RIVALS LAN G-2 (2 messages): ~ Tanish", "DISTRICT RIVALS LAN G-2")]
    [InlineData("DISTRICT RIVALS LAN G-2 (2 ...", "DISTRICT RIVALS LAN G-2")]
    [InlineData("DISTRICT RIVALS LAN G-2 (2…", "DISTRICT RIVALS LAN G-2")]
    [InlineData("DISTRICT RIVALS LAN G-2 (12 msg...", "DISTRICT RIVALS LAN G-2")]
    [InlineData("Project Team (2026)", "Project Team (2026)")]
    [InlineData("Mummy", "Mummy")]
    public void NormalizeChatName_StripsNotificationCountsWithoutBreakingRealGroups(string input, string expected)
    {
        Assert.Equal(expected, WhatsAppSyncService.NormalizeChatName(input));
    }

    [Theory]
    [InlineData("Mummy - 0:39", "[CALL:voice] Voice call | In call · Tap ...", true)]
    [InlineData("Mummy - 2:59", "+91 84138 52030", true)]
    [InlineData("Mummy - Ringing", "[CALL:voice] Voice call | Ringing", true)]
    [InlineData("DISTRICT RIVALS LAN G-2", "2 new messages", true)]
    [InlineData("Mummy", "[CALL:voice] Voice call | 2 min", false)]
    [InlineData("Mummy", "[CALL:voice] Missed voice call", false)]
    [InlineData("DISTRICT RIVALS LAN G-2", "🎤 Sent a voice message (0:08)", false)]
    public void IsLiveCallNoise_FiltersOngoingCallAndSummarySpam(string chat, string msg, bool expected)
    {
        Assert.Equal(expected, WhatsAppSyncService.IsLiveCallNoise(chat, msg));
    }

    [Fact]
    public void MessagesMatchForDedup_MatchesTruncatedAndSenderPrefixedGroupDuplicates()
    {
        Assert.True(WhatsAppSyncService.MessagesMatchForDedup(
            "~ Tanish: 🎤 Sent a voice message (...",
            "🎤 Sent a voice message (0:08)"));

        Assert.True(WhatsAppSyncService.MessagesMatchForDedup(
            "~ Tanish: Kal shaam ko milte hain",
            "Kal shaam ko milte hain"));

        Assert.False(WhatsAppSyncService.MessagesMatchForDedup(
            "Hello bro",
            "Bye bro"));
    }
}
