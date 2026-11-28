using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The command line: the caller is stated, never inferred (DESIGN.md §6.1, SPEC/01 §11).</summary>
public sealed class CommandLineTests
{
    [Fact]
    public void Windows_caller()
    {
        Assert.True(CommandLine.TryParse(["--caller", "windows"], testSwitches: false, out var command, out _));
        Assert.Equal(new ShimCommand(ShimMode.Agent, CallerInfo.Windows), command);
    }

    [Fact]
    public void Wsl_caller_carries_distro_and_automount_in_any_order()
    {
        Assert.True(CommandLine.TryParse(["--automount", "/mnt", "--distro", "Ubuntu-24.04", "--caller", "wsl"], testSwitches: false, out var command, out _));
        Assert.Equal(new ShimCommand(ShimMode.Agent, new CallerInfo(CallerPlatform.Wsl, "Ubuntu-24.04", "/mnt")), command);
    }

    [Fact]
    public void Root_automount_is_accepted()
    {
        Assert.True(CommandLine.TryParse(["--caller", "wsl", "--distro", "Debian", "--automount", "/"], testSwitches: false, out var command, out _));
        Assert.Equal("/", command!.Caller!.Automount);
    }

    [Fact]
    public void Deny_check_stands_alone()
    {
        Assert.True(CommandLine.TryParse(["--deny-check"], testSwitches: false, out var command, out _));
        Assert.Equal(ShimMode.DenyCheck, command!.Mode);
        Assert.False(CommandLine.TryParse(["--deny-check", "--caller", "windows"], testSwitches: true, out _, out _));
    }

    [Fact]
    public void Shell_hooks_take_an_optional_wsl_root()
    {
        Assert.True(CommandLine.TryParse(["--shell-warning"], testSwitches: false, out var command, out _));
        Assert.Equal(new ShimCommand(ShimMode.ShellWarning), command);
        Assert.True(CommandLine.TryParse(["--shell-warning", "--wsl-root", @"\\wsl.localhost\Ubuntu\"], testSwitches: false, out command, out _));
        Assert.Equal(new ShimCommand(ShimMode.ShellWarning, WslRoot: @"\\wsl.localhost\Ubuntu\"), command);
        Assert.True(CommandLine.TryParse(["--codex-deny-check", "--wsl-root", @"\\wsl$\Debian\"], testSwitches: false, out command, out _));
        Assert.Equal(new ShimCommand(ShimMode.CodexDenyCheck, WslRoot: @"\\wsl$\Debian\"), command);
        // wslpath can fail in the hook script; an empty root is no root, never a usage error.
        Assert.True(CommandLine.TryParse(["--shell-warning", "--wsl-root", ""], testSwitches: false, out command, out _));
        Assert.Equal(new ShimCommand(ShimMode.ShellWarning), command);
    }

    [Theory]
    [InlineData("--deny-check", "--wsl-root", "x")]
    [InlineData("--shell-warning", "--wsl-root")]
    [InlineData("--shell-warning", "--caller", "windows")]
    [InlineData("--wsl-root", "x", "--shell-warning")]
    [InlineData("--shell-warning", "--wsl-root", "x", "--wsl-root", "y")]
    public void Hook_modes_refuse_other_options(params string[] args)
    {
        Assert.False(CommandLine.TryParse(args, testSwitches: true, out var command, out var error));
        Assert.Null(command);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData]
    [InlineData("--caller")]
    [InlineData("--caller", "linux")]
    [InlineData("--caller", "WINDOWS")]
    [InlineData("--caller", "windows", "--caller", "windows")]
    [InlineData("--caller", "windows", "--distro", "Ubuntu")]
    [InlineData("--caller", "windows", "--automount", "/mnt")]
    [InlineData("--caller", "wsl")]
    [InlineData("--caller", "wsl", "--distro", "Ubuntu")]
    [InlineData("--caller", "wsl", "--automount", "/mnt")]
    [InlineData("--caller", "wsl", "--distro", "", "--automount", "/mnt")]
    [InlineData("--caller", "wsl", "--distro", "a/b", "--automount", "/mnt")]
    [InlineData("--caller", "wsl", "--distro", "Ubuntu", "--automount", "mnt")]
    [InlineData("--caller", "wsl", "--distro", "Ubuntu", "--automount", "")]
    [InlineData("--distro", "Ubuntu", "--automount", "/mnt")]
    [InlineData("--caller", "windows", "--verbose")]
    [InlineData("--help")]
    [InlineData("windows")]
    public void Anything_else_is_a_usage_error(params string[] args)
    {
        Assert.False(CommandLine.TryParse(args, testSwitches: true, out var command, out var error));
        Assert.Null(command);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.DoesNotContain("(Parameter", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Instance_is_taken_only_when_test_switches_are_allowed()
    {
        Assert.True(CommandLine.TryParse(["--caller", "windows", "--instance", "smoke-1"], testSwitches: true, out var command, out _));
        Assert.Equal("smoke-1", command!.Instance);

        Assert.False(CommandLine.TryParse(["--caller", "windows", "--instance", "smoke-1"], testSwitches: false, out _, out var error));
        Assert.Contains("Debug", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Smoke")]
    [InlineData("-x")]
    [InlineData("a_b")]
    [InlineData("")]
    public void Invalid_instance_names_are_refused(string instance) =>
        Assert.False(CommandLine.TryParse(["--caller", "windows", "--instance", instance], testSwitches: true, out _, out _));

    [Fact]
    public void Usage_names_every_mode_and_the_instance_switch_only_in_debug()
    {
        var release = CommandLine.Usage(testSwitches: false);
        Assert.Contains("--caller windows", release, StringComparison.Ordinal);
        Assert.Contains("--caller wsl --distro <name> --automount <root>", release, StringComparison.Ordinal);
        Assert.Contains("--deny-check", release, StringComparison.Ordinal);
        Assert.DoesNotContain("--instance", release, StringComparison.Ordinal);
        Assert.Contains("--instance", CommandLine.Usage(testSwitches: true), StringComparison.Ordinal);
    }
}
