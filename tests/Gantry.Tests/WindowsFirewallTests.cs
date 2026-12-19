using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Windows;
using Gantry.Testing;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsFirewallTests
{
    private const string StepName = "Ensure firewall rule";
    private const string Kind = "win-firewall-rule";

    private static readonly WindowsFirewallRule DefaultRule = new("Gantry-HTTPS")
    {
        Direction = WindowsFirewallDirection.Inbound,
        Action = WindowsFirewallAction.Allow,
        Protocol = WindowsFirewallProtocol.Tcp,
        LocalPorts = ["443"],
        RemoteAddresses = ["10.0.0.0/24"],
        Profiles = WindowsFirewallProfiles.Domain | WindowsFirewallProfiles.Private,
        Enabled = true
    };

    private static string MatchingJson =>
        """{"direction":"Inbound","action":"Allow","enabled":"True","profile":"Domain, Private","protocol":"TCP","localPort":["443"],"remotePort":["Any"],"remoteAddress":["10.0.0.0/255.255.255.0"],"program":"Any","description":""}""";

    [Fact]
    public async Task PlanAndApplyCreateAbsentRule()
    {
        var pipeline = Build(DefaultRule, new ChangeResult(true));
        var (probe, create) = Commands(pipeline, Success("absent"));
        var fixture = Fixture(target => target
            .WithCommandResponse(probe, Success("absent"))
            .WithCommandResponse(create, Success("changed")));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded()
            .AssertStep("windows", StepName, PlanDisposition.Change)
            .AssertReconcile("windows", StepName, Kind, true);
        Assert.Equal("Firewall rule is absent. Create rule.", Assert.Single(plan.Steps, s => s.Path[^1] == StepName).Summary);

        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded()
            .AssertStep("windows", StepName, StepOutcome.Changed)
            .AssertReconcile("windows", StepName, Kind, true);
        fixture.Target("windows").AssertCommandInvoked(create, 1);
    }

    [Fact]
    public async Task MatchingRuleWithIpv4NetmaskIsConvergedNoChange()
    {
        var pipeline = Build(DefaultRule, new ChangeResult(false));
        var (probe, _) = Commands(pipeline, Success("absent"));
        var fixture = Fixture(target => target.WithCommandResponse(probe, Success(MatchingJson)));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded()
            .AssertStep("windows", StepName, PlanDisposition.NoChange)
            .AssertReconcile("windows", StepName, Kind, false);
        Assert.Equal("Firewall rule matches desired configuration.", Assert.Single(plan.Steps, s => s.Path[^1] == StepName).Summary);

        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded()
            .AssertStep("windows", StepName, StepOutcome.Unchanged)
            .AssertReconcile("windows", StepName, Kind, false);
    }

    [Fact]
    public async Task MatchingRuleWithAllProfilesAsDomainPrivatePublicMatchesAny()
    {
        var rule = DefaultRule with { Profiles = WindowsFirewallProfiles.Any };
        var pipeline = Build(rule, new ChangeResult(false));
        var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
        var probe = node.Probe.Windows.Script;
        var probeJson = MatchingJson.Replace("\"Domain, Private\"", "\"Domain, Private, Public\"", StringComparison.Ordinal);
        var fixture = Fixture(target => target.WithCommandResponse(probe, Success(probeJson)));

        (await fixture.PlanAsync(pipeline))
            .AssertSucceeded()
            .AssertStep("windows", StepName, PlanDisposition.NoChange);
    }

    [Theory]
    [InlineData("direction", "\"Inbound\"", "\"Outbound\"")]
    [InlineData("action", "\"Allow\"", "\"Block\"")]
    [InlineData("enabled", "\"True\"", "\"False\"")]
    [InlineData("profiles", "\"Domain, Private\"", "\"Public\"")]
    [InlineData("protocol", "\"TCP\"", "\"UDP\"")]
    [InlineData("localPorts", "[\"443\"]", "[\"8443\"]")]
    [InlineData("remotePorts", "[\"Any\"]", "[\"50000\"]")]
    [InlineData("remoteAddresses", "[\"10.0.0.0/255.255.255.0\"]", "[\"10.0.1.0/24\"]")]
    [InlineData("program", "\"Any\"", "\"C:\\\\Apps\\\\other.exe\"")]
    public async Task DriftedRulePlansAndAppliesUpdate(string driftedField, string from, string to)
    {
        var driftedJson = MatchingJson.Replace(from, to, StringComparison.Ordinal);
        var pipeline = Build(DefaultRule, new ChangeResult(true));
        var (probe, update) = Commands(pipeline, Success(driftedJson));
        var fixture = Fixture(target => target
            .WithCommandResponse(probe, Success(driftedJson))
            .WithCommandResponse(update, Success("changed")));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded()
            .AssertStep("windows", StepName, PlanDisposition.Change)
            .AssertReconcile("windows", StepName, Kind, true);
        Assert.Contains(driftedField, Assert.Single(plan.Steps, s => s.Path[^1] == StepName).Summary);
        Assert.Contains("Set-NetFirewallRule", update);

        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded()
            .AssertStep("windows", StepName, StepOutcome.Changed);
        fixture.Target("windows").AssertCommandInvoked(update, 1);
    }

    [Fact]
    public async Task RemoveRuleWhenPresentAndSkipWhenAbsent()
    {
        var removeRule = new WindowsFirewallRule("Gantry-Old", Installed: false);
        var pipeline = Build(removeRule, new ChangeResult(true));
        var (probe, remove) = Commands(pipeline, Success(MatchingJson));
        var fixture = Fixture(target => target
            .WithCommandResponses(probe, Success(MatchingJson), Success(MatchingJson), Success("absent"))
            .WithCommandResponse(remove, Success("changed")));

        Assert.Contains("Remove-NetFirewallRule -Name $ruleName -ErrorAction Stop", remove);
        var apply1 = await fixture.ApplyAsync(pipeline);
        apply1.AssertSucceeded().AssertStep("windows", StepName, StepOutcome.Changed);
        fixture.Target("windows").AssertCommandInvoked(remove, 1);

        var absentPipeline = Build(removeRule, new ChangeResult(false));
        var absentFixture = Fixture(target => target.WithCommandResponse(probe, Success("absent")));
        var apply2 = await absentFixture.ApplyAsync(absentPipeline);
        apply2.AssertSucceeded().AssertStep("windows", StepName, StepOutcome.Unchanged);
        absentFixture.Target("windows").AssertCommandInvoked(remove, 0);
    }

    [Fact]
    public async Task CreatedRuleIsIdempotentAfterConvergence()
    {
        var pipeline = Build(DefaultRule);
        var (probe, create) = Commands(pipeline, Success("absent"));
        var fixture = Fixture(target => target
            .WithCommandResponses(probe, Success("absent"), Success("absent"), Success(MatchingJson))
            .WithCommandResponse(create, Success("changed")));

        (await fixture.AssertIdempotentAsync(pipeline)).AssertReconcile("windows", StepName, Kind, false);
        fixture.Target("windows").AssertCommandInvoked(create, 1);
    }

    [Fact]
    public async Task WindowsOnlyProfileAndDefaultName()
    {
        var pipeline = PipelineBuilder.Build("fw", graph =>
            graph.EnsureWindowsFirewallRule(new WindowsFirewallRule("Gantry-Web") { LocalPorts = ["80"] }));
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        Assert.Equal("Ensure Windows firewall rule Gantry-Web installed", node.Name);
        Assert.True(node.Probe.HasWindows);
        Assert.False(node.Probe.HasLinux);

        var fixture = new PipelineFixture().WithTarget(new TargetHost("linux", "linux", TargetOs.Linux));
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.Empty(fixture.Target("linux").Commands);
    }

    [Fact]
    public void SafetyGuardRejectsBroadInboundBlockRulesUnlessScopedOrOptedIn()
    {
        // Unconstrained inbound TCP block -> rejected
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("Block-All-Tcp")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Tcp
        }));

        // Unconstrained inbound Any protocol block -> rejected
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("Block-All")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Any
        }));

        // 1-65535 + 0.0.0.0/0 -> still unconstrained, rejected
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("Block-All-Range")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Tcp,
            LocalPorts = ["1-65535"],
            RemoteAddresses = ["0.0.0.0/0"]
        }));

        // Explicit opt-in -> allowed
        Build(new WindowsFirewallRule("Block-All-OptIn")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Any,
            AllowBroadInboundBlock = true
        });

        // Scoped by LocalPorts -> allowed
        Build(new WindowsFirewallRule("Block-Smb")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Tcp,
            LocalPorts = ["445"]
        });

        // Scoped by RemoteAddresses -> allowed
        Build(new WindowsFirewallRule("Block-Bad-Subnet")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Tcp,
            RemoteAddresses = ["198.51.100.0/24"]
        });

        // Scoped by Program -> allowed
        Build(new WindowsFirewallRule("Block-App")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Tcp,
            Program = @"C:\Apps\untrusted.exe"
        });

        // Outbound block -> allowed
        Build(new WindowsFirewallRule("Block-Outbound")
        {
            Direction = WindowsFirewallDirection.Outbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Any
        });

        // Removal of a broad block rule -> always allowed
        Build(new WindowsFirewallRule("Remove-Broad-Block", Installed: false)
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Any
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" Leading")]
    [InlineData("Trailing ")]
    [InlineData("Rule*")]
    [InlineData("Rule?")]
    [InlineData("Rule[1]")]
    [InlineData("Rule\nName")]
    public void RejectsMalformedRuleName(string? name) =>
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsFirewallRule(name!)));

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("080")]
    [InlineData("8080-8000")]
    [InlineData("abc")]
    [InlineData("80 ")]
    public void RejectsInvalidPorts(string port) =>
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("PortTest") { LocalPorts = [port] }));

    [Theory]
    [InlineData("10.1")]
    [InlineData("999.0.0.1")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/08")]
    [InlineData("2001:db8::/129")]
    [InlineData("fe80::1%1")]
    [InlineData("not-an-ip")]
    public void RejectsInvalidRemoteAddresses(string address) =>
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("AddrTest") { RemoteAddresses = [address] }));

    [Fact]
    public void RejectsIncompatibleOptions()
    {
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("x") { LocalPorts = ["Any", "80"] }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("x") { RemoteAddresses = ["Any", "10.0.0.1"] }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("x") { Protocol = WindowsFirewallProtocol.Any, LocalPorts = ["80"] }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("x") { Protocol = WindowsFirewallProtocol.IcmpV4, RemotePorts = ["80"] }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("x") { Program = @"relative\app.exe" }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("x") { Program = @"\\server\share\app.exe" }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsFirewallRule("x") { Description = "bad\ndesc" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsFirewallRule("x") { Profiles = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsFirewallRule("x") { Profiles = (WindowsFirewallProfiles)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsFirewallRule("x") { Direction = (WindowsFirewallDirection)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsFirewallRule("x") { Action = (WindowsFirewallAction)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsFirewallRule("x") { Protocol = (WindowsFirewallProtocol)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsFirewallRule("x") { Timeout = TimeSpan.Zero }));
    }

    [Theory]
    [InlineData(1, "", "Access denied")]
    [InlineData(0, "", "")]
    [InlineData(0, "not-json", "")]
    [InlineData(0, "{}", "")]
    [InlineData(0, "absent", "Unexpected stderr")]
    public async Task InvalidProbeFailsWithoutMutating(int code, string stdout, string stderr)
    {
        var pipeline = Build(DefaultRule);
        var (probe, create) = Commands(pipeline, Success("absent"));
        var fixture = Fixture(target => target.WithCommandResponse(probe, new CommandResult(code, stdout, stderr)));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        fixture.Target("windows").AssertCommandInvoked(create, 0);
    }

    [Fact]
    public void EscapesQuotesAndSubexpressionsInGeneratedScripts()
    {
        var rule = new WindowsFirewallRule("O'Brien’s $(evil)")
        {
            LocalPorts = ["443", "8000-8080"],
            RemoteAddresses = ["2001:db8::/32", "10.0.0.1"],
            Program = @"C:\O'Brien’s Apps\$(app)\svc.exe",
            Description = "Allow 'O'Brien’s' $(test)"
        };
        var (probe, create) = Commands(Build(rule), Success("absent"));

        Assert.Contains("$ruleName = 'O''Brien’’s $(evil)'", probe);
        Assert.Contains("$ruleName = 'O''Brien’’s $(evil)'", create);
        Assert.Contains(@"-Program 'C:\O''Brien’’s Apps\$(app)\svc.exe'", create);
        Assert.Contains("-Description 'Allow ''O''Brien’’s'' $(test)'", create);
        Assert.DoesNotContain("Remove-NetFirewallRule -All", create);
    }

    [Theory]
    [InlineData(WindowsFirewallProtocol.Tcp, true)]
    [InlineData(WindowsFirewallProtocol.Udp, true)]
    [InlineData(WindowsFirewallProtocol.Any, true)]
    [InlineData(WindowsFirewallProtocol.IcmpV4, true)]
    [InlineData(WindowsFirewallProtocol.IcmpV6, false)]
    public async Task GeneratedScriptsParseInPowerShell(WindowsFirewallProtocol protocol, bool installed)
    {
        if (!PowerShellAvailable())
            return;

        var rule = new WindowsFirewallRule("O'Brien’s Rule", installed)
        {
            Protocol = protocol,
            LocalPorts = protocol is WindowsFirewallProtocol.Tcp or WindowsFirewallProtocol.Udp ? ["80", "443", "8000-8080"] : null,
            RemoteAddresses = ["10.0.0.0/24", "2001:db8::1"],
            Profiles = WindowsFirewallProfiles.Domain | WindowsFirewallProfiles.Private,
            Program = @"C:\Program Files\O'Brien\svc.exe",
            Description = "Managed by Gantry"
        };
        var pipeline = Build(rule);
        var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
        var values = new NoValues();
        var scripts = new List<string> { node.Probe.Windows.Script };
        if (installed)
        {
            var createPlan = node.Evaluate(Success("absent"), values);
            scripts.Add(node.BuildApply(createPlan.State, values).Script);
            var updatePlan = node.Evaluate(Success(MatchingJson.Replace("\"Allow\"", "\"Block\"", StringComparison.Ordinal)), values);
            scripts.Add(node.BuildApply(updatePlan.State, values).Script);
        }
        else
        {
            var removePlan = node.Evaluate(Success(MatchingJson), values);
            scripts.Add(node.BuildApply(removePlan.State, values).Script);
        }

        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);
        foreach (var script in scripts)
        {
            var result = await shell.ExecuteAsync(new ShellCommand(
                $"[void][scriptblock]::Create({ShellProtocol.QuotePowerShell(script)})"));
            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.StandardError);
        }
    }

    [Fact]
    public async Task ProbeAndCreateExecuteAgainstMockedNetSecurityCmdlets()
    {
        if (!PowerShellAvailable())
            return;

        const string mockCmdlets = """
            $script:Rules = @{}
            function Get-NetFirewallRule {
                [CmdletBinding()]
                param([string]$Name)
                if (-not $script:Rules.ContainsKey($Name)) {
                    $err = [System.Management.Automation.ErrorRecord]::new(
                        [System.Exception]::new('Not found'),
                        'CmdletizationQuery_NotFound_Name',
                        [System.Management.Automation.ErrorCategory]::ObjectNotFound,
                        $Name)
                    $PSCmdlet.ThrowTerminatingError($err)
                }
                $script:Rules[$Name]
            }
            function Get-NetFirewallPortFilter {
                [CmdletBinding()]
                param([Parameter(ValueFromPipeline)]$InputObject)
                process {
                    [pscustomobject]@{
                        Protocol = $InputObject.Protocol
                        LocalPort = $InputObject.LocalPort
                        RemotePort = $InputObject.RemotePort
                    }
                }
            }
            function Get-NetFirewallAddressFilter {
                [CmdletBinding()]
                param([Parameter(ValueFromPipeline)]$InputObject)
                process { [pscustomobject]@{ RemoteAddress = $InputObject.RemoteAddress } }
            }
            function Get-NetFirewallApplicationFilter {
                [CmdletBinding()]
                param([Parameter(ValueFromPipeline)]$InputObject)
                process { [pscustomobject]@{ Program = $InputObject.Program } }
            }
            function New-NetFirewallRule {
                [CmdletBinding()]
                param(
                    [string]$Name, [string]$DisplayName, [string]$Direction, [string]$Action,
                    [string]$Protocol, [string[]]$Profile, [string]$Enabled,
                    [string[]]$LocalPort = @('Any'), [string[]]$RemotePort = @('Any'),
                    [string[]]$RemoteAddress = @('Any'), [string]$Program = 'Any', [string]$Description = ''
                )
                $script:Rules[$Name] = [pscustomobject]@{
                    Name = $Name
                    DisplayName = $DisplayName
                    Direction = $Direction
                    Action = $Action
                    Protocol = $Protocol
                    Profile = ($Profile -join ', ')
                    Enabled = $Enabled
                    LocalPort = $LocalPort
                    RemotePort = $RemotePort
                    RemoteAddress = $RemoteAddress
                    Program = $Program
                    Description = $Description
                }
            }

            """;

        var pipeline = Build(DefaultRule);
        var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
        var values = new NoValues();
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);

        var setup = await shell.ExecuteAsync(new ShellCommand(mockCmdlets));
        Assert.Equal(0, setup.ExitCode);

        var probe1 = await shell.ExecuteAsync(node.Probe.Windows);
        Assert.Equal(0, probe1.ExitCode);
        var plan1 = node.Evaluate(probe1, values);
        Assert.True(plan1.Changed);

        var apply = await shell.ExecuteAsync(node.BuildApply(plan1.State, values));
        Assert.Equal(0, apply.ExitCode);
        Assert.Equal(new ChangeResult(true), node.Result!(apply));

        var probe2 = await shell.ExecuteAsync(node.Probe.Windows);
        Assert.Equal(0, probe2.ExitCode);
        var plan2 = node.Evaluate(probe2, values);
        Assert.False(plan2.Changed);
    }

    [Theory]
    [InlineData("1-30000", "30001-65535")]
    [InlineData("1-40000", "20000-65535")]
    [InlineData("1", "2-65534", "65535")]
    [InlineData("5985")]
    [InlineData("5986")]
    [InlineData("22")]
    [InlineData("3389")]
    [InlineData("1-10000")]
    public void RejectsBroadInboundBlockAcrossAdjacentOrOverlappingPortRanges(params string[] ports)
    {
        var rule = new WindowsFirewallRule("Block Split All")
        {
            Direction = WindowsFirewallDirection.Inbound,
            Action = WindowsFirewallAction.Block,
            Protocol = WindowsFirewallProtocol.Tcp,
            LocalPorts = ports
        };

        var error = Assert.Throws<ArgumentException>(() => Build(rule));
        Assert.Contains("AllowBroadInboundBlock", error.Message);
    }

    [Fact]
    public void NormalizesCidrHostBitsAndFullLengthPrefixes()
    {
        var rule = new WindowsFirewallRule("Allow Subnet")
        {
            LocalPorts = ["443"],
            RemoteAddresses = ["10.0.0.5/24", "192.168.1.9/32", "2001:db8::1/128", "2001:db8::5/64"]
        };
        var (_, apply) = Commands(Build(rule), Success("absent"));
        Assert.Contains("'10.0.0.0/24'", apply);
        Assert.Contains("'192.168.1.9'", apply);
        Assert.DoesNotContain("192.168.1.9/32", apply);
        Assert.Contains("'2001:db8::1'", apply);
        Assert.DoesNotContain("2001:db8::1/128", apply);
        Assert.Contains("'2001:db8::/64'", apply);
    }

    private static Pipeline Build(WindowsFirewallRule rule, ChangeResult? expected = null) =>
        PipelineBuilder.Build("firewall", graph =>
        {
            var result = graph.EnsureWindowsFirewallRule(rule, StepName);
            if (expected is not null)
                graph.Assert(graph.Compute(result, value => value == expected));
        });

    private static (string Probe, string Mutation) Commands(Pipeline pipeline, CommandResult probeResponse)
    {
        var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
        var values = new NoValues();
        var plan = node.Evaluate(probeResponse, values);
        Assert.True(plan.Changed);
        return (node.Probe.Windows.Script, node.BuildApply(plan.State, values).Script);
    }

    private static PipelineFixture Fixture(Action<TargetFixture> configure) =>
        new PipelineFixture().WithTarget(new TargetHost("windows", "windows", TargetOs.Windows), configure);

    private static CommandResult Success(string output) => new(0, output + "\r\n", "");

    private static bool PowerShellAvailable() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Any(directory => File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")));

    private sealed class NoValues : IValueReader
    {
        public T Read<T>(ValueRef<T> reference) => throw new InvalidOperationException("Unexpected value dependency.");
    }
}
