using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Errors;
using Xunit;

namespace SwAgent.Core.Tests.Errors;

public sealed class ErrorCodeTests
{
    // DESIGN.md §10.5, in its order.
    private static readonly string[] DesignCodes =
    [
        "bridge_unavailable", "bridge_restarted", "sw_not_running", "sw_lost", "sw_busy", "sw_rejected",
        "sw_modal_dialog", "user_busy", "write_busy", "preflight_failed", "set_refused", "not_confirmed", "cancelled",
        "timeout", "verify_failed", "verify_incomplete", "stale_change", "compile_error", "rejected_symbol",
        "query_failed", "invalid_argument", "not_owner", "not_found", "sw_faulted",
        "extension_failed", "extension_disabled", "extension_unavailable", "extension_invalid", "extension_timeout",
    ];

    [Fact]
    public void Codes_are_exactly_the_design_list() =>
        Assert.Equal(DesignCodes, Enum.GetValues<ErrorCode>().Select(c => c.ToWire()));

    [Fact]
    public void Json_name_equals_the_wire_name_and_parses_back()
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        foreach (var code in Enum.GetValues<ErrorCode>())
        {
            Assert.Equal($"\"{code.ToWire()}\"", JsonSerializer.Serialize(code, options));
            Assert.True(ErrorCodes.TryParse(code.ToWire(), out var parsed));
            Assert.Equal(code, parsed);
        }
        Assert.False(ErrorCodes.TryParse("SwBusy", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => ((ErrorCode)99).ToWire());
        Assert.False(ErrorCodes.TryParse(null, out _));
    }
}
