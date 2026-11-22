using SwAgent.Bridge.Tray;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class NotificationActionsTests
{
    [Fact]
    public async Task Notices_are_single_use_subject_and_lifetime_bound()
    {
        var actions = new NotificationActions(TimeProvider.System);
        var restarted = new NotificationActions(TimeProvider.System);
        var subject = "first";
        var old = actions.Add(Review("first"));
        subject = "second";
        var current = actions.Add(Review("second"));
        Assert.Null(restarted.Take(old));
        Assert.Null(restarted.Take(current));
        Assert.False(await actions.Take(old)!());
        Assert.True(await actions.Take(current)!());
        Assert.Null(actions.Take(current));

        Func<Task<bool>> Review(string expected) => () => Task.FromResult(subject == expected);
    }

    [Theory]
    [InlineData("sw-agent-notice://activate/7b281b4f9d134d81880440b8fd188075", null)]
    [InlineData("sw-agent-notice-test-1://activate/7b281b4f9d134d81880440b8fd188075", "test-1")]
    public void Protocol_route_requires_a_valid_instance_and_token(string uri, string? expected)
    {
        Assert.True(DesktopNotifications.TryParseActivation(uri, out var instance, out var token));
        Assert.Equal(expected, instance);
        Assert.NotEqual(Guid.Empty, token);
        Assert.False(DesktopNotifications.TryParseActivation(uri + "#ignored", out _, out _));
        Assert.False(DesktopNotifications.TryParseActivation(uri.Replace("activate", "other", StringComparison.Ordinal), out _, out _));
    }
}
