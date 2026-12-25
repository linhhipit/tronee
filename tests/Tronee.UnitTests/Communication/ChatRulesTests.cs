using Tronee.Api.Features.Communication.Chat;

namespace Tronee.UnitTests.Communication;

public sealed class ChatRulesTests
{
    [Theory]
    [InlineData("  Phòng còn không?\r\nEm muốn xem.  ", "Phòng còn không?\nEm muốn xem.")]
    [InlineData("<b>giữ nguyên</b>\tvăn bản", "<b>giữ nguyên</b>\tvăn bản")]
    [InlineData(" \r\n\t ", null)]
    [InlineData(null, null)]
    public void BodyKeepsPlainTextAndDropsOuterSpaces(string? input, string? expected)
    {
        Assert.True(ChatRules.TryNormalizeBody(input, out var body));
        Assert.Equal(expected, body);
    }

    [Fact]
    public void BodyAcceptsTheLimitAndRejectsLongerTextAndControlCharacters()
    {
        Assert.True(ChatRules.TryNormalizeBody(new string('ă', ChatRules.MaximumBodyLength), out _));
        Assert.False(ChatRules.TryNormalizeBody(new string('ă', ChatRules.MaximumBodyLength + 1), out _));
        Assert.False(ChatRules.TryNormalizeBody("a\0b", out _));
        Assert.False(ChatRules.TryNormalizeBody("a\u001bb", out _));
        Assert.True(ChatRules.HasForbiddenCharacter("a\u001bb"));
        Assert.False(ChatRules.HasForbiddenCharacter(new string('ă', ChatRules.MaximumBodyLength + 1)));
        Assert.False(ChatRules.HasForbiddenCharacter("dòng một\r\n\tdòng hai\r"));
        Assert.False(ChatRules.HasForbiddenCharacter(null));
    }

    [Fact]
    public void PairHasOneOrderThatMatchesTheTextOrderOfPostgresUuids()
    {
        for (var index = 0; index < 200; index++)
        {
            var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
            var (low, high) = ChatRules.Pair(first, second);
            Assert.Equal((low, high), ChatRules.Pair(second, first));
            Assert.True(string.CompareOrdinal(low.ToString("N"), high.ToString("N")) < 0);
        }
    }

    [Fact]
    public void LimitsCountEachAccountSeparately()
    {
        using var limits = new ChatLimits(new(MessagesPerMinute: 2, NewConversationsPerHour: 3, NewConversationsPerDay: 1));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.True(limits.AllowsMessage(first, out _));
        Assert.True(limits.AllowsMessage(first, out _));
        Assert.False(limits.AllowsMessage(first, out var wait));
        Assert.InRange(wait, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        Assert.True(limits.AllowsMessage(second, out _));

        Assert.True(limits.AllowsNewConversation(first, out _));
        Assert.False(limits.AllowsNewConversation(first, out var day));
        Assert.True(day > TimeSpan.FromHours(1));
        Assert.True(limits.AllowsNewConversation(second, out _));
    }
}
