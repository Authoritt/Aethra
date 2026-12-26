using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure.Provisioning;
using Aethra.Modules.Vms.Infrastructure.Security;
using Aethra.Shared.Contracts.Containers;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;
using ISshClient = Aethra.Modules.Vms.Infrastructure.Provisioning.ISshClient;
using ISshCommand = Aethra.Modules.Vms.Infrastructure.Provisioning.ISshCommand;

namespace Aethra.Modules.Vms.Tests;

/// <summary>
/// GH-69: el runtime de contenedores es una precondición de la instalación. En TODAS estas pruebas el
/// registro dice que el satélite está conectado, porque el defecto era justo ese: el handshake daba la
/// instalación por buena sobre una VM sin Docker/Podman utilizable.
/// </summary>
public sealed class RuntimePreflightTests
{
    private static readonly byte[] HostKey = [0x00, 0x00, 0x00, 0x04, 0x74, 0x65, 0x73, 0x74];

    [Theory]
    [InlineData("docker")]
    [InlineData("podman")]
    public async Task Missing_runtime_without_auto_install_fails_before_installing_the_satellite(string runtime)
    {
        var vm = new FakeVm(runtime) { Present = false };

        var result = await InstallAsync(vm, runtime, installRuntime: false);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("runtime_missing");
        result.ErrorMessage.Should().Contain(runtime).And.Contain("installContainerRuntime=true");
        vm.SatelliteTouched.Should().BeFalse();
        vm.InstallAttempts.Should().Be(0);
    }

    [Theory]
    [InlineData("docker", "docker version")]
    [InlineData("podman", "podman info")]
    public async Task Present_and_usable_runtime_installs_the_satellite(string runtime, string expectedCheck)
    {
        var vm = new FakeVm(runtime) { Present = true };

        var result = await InstallAsync(vm, runtime, installRuntime: false);

        result.Success.Should().BeTrue(result.ErrorMessage);
        vm.InstallAttempts.Should().Be(0);
        var check = vm.Commands.FindIndex(c => c.Contains(expectedCheck, StringComparison.Ordinal));
        var download = vm.Commands.FindIndex(c => c.Contains("/api/satellite/binary", StringComparison.Ordinal));
        check.Should().BeGreaterThanOrEqualTo(0).And.BeLessThan(download);
    }

    [Theory]
    [InlineData("docker", false)]
    [InlineData("podman", false)]
    [InlineData("docker", true)]
    [InlineData("podman", true)]
    public async Task Present_but_unusable_runtime_fails_before_installing_the_satellite(string runtime,
        bool installRuntime)
    {
        var vm = new FakeVm(runtime) { Present = true, Usable = false };

        var result = await InstallAsync(vm, runtime, installRuntime);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("runtime_unusable");
        result.ErrorMessage.Should().Contain("daemon not running");
        vm.SatelliteTouched.Should().BeFalse();
    }

    [Theory]
    [InlineData("docker")]
    [InlineData("podman")]
    public async Task Auto_installed_runtime_is_rechecked_before_continuing(string runtime)
    {
        var vm = new FakeVm(runtime) { Present = false };

        var result = await InstallAsync(vm, runtime, installRuntime: true);

        result.Success.Should().BeTrue(result.ErrorMessage);
        vm.InstallAttempts.Should().Be(1);
        vm.UsabilityChecks.Should().Be(1);
    }

    [Theory]
    // El gestor de paquetes falla.
    [InlineData(100, false, true, "runtime_install_failed")]
    // Sale con 0, pero el ejecutable no aparece.
    [InlineData(0, false, true, "runtime_install_failed")]
    // Queda el ejecutable, pero el servicio no responde.
    [InlineData(0, true, false, "runtime_unusable")]
    public async Task Failed_auto_install_never_reaches_the_satellite(int packageExitCode,
        bool presentAfterInstall, bool usable, string expectedCode)
    {
        var vm = new FakeVm("docker")
        {
            Present = false,
            PackageExitCode = packageExitCode,
            PresentAfterInstall = presentAfterInstall,
            Usable = usable,
        };

        var result = await InstallAsync(vm, "docker", installRuntime: true);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(expectedCode);
        vm.InstallAttempts.Should().Be(1);
        vm.SatelliteTouched.Should().BeFalse();
    }

    [Fact]
    public async Task Unknown_runtime_is_rejected_without_reaching_the_shell()
    {
        // Reinstall no valida ContainerRuntime, y el valor acaba interpolado en un comando remoto.
        var vm = new FakeVm("docker") { Present = true };

        var result = await InstallAsync(vm, "docker; reboot", installRuntime: true);

        result.ErrorCode.Should().Be("runtime_unsupported");
        vm.Commands.Should().NotContain(c => c.Contains("reboot", StringComparison.Ordinal));
    }

    private static Task<InstallResult> InstallAsync(FakeVm vm, string runtime, bool installRuntime)
    {
        var provisioner = new RenciSshProvisioner(new ConnectedRegistry(),
            NullLogger<RenciSshProvisioner>.Instance, vm);
        var options = new InstallOptions(
            CentralUrl: "http://central.aethra.internal",
            TokenPlaintext: "sat_token_test_123",
            ContainerRuntime: runtime,
            InstallContainerRuntime: installRuntime,
            ExpectedHostKeyFingerprint: SshHostKeyHelper.FormatFingerprint(HostKey));
        return provisioner.InstallSatelliteAsync("vm_123",
            new SshCredentials("192.0.2.10", 22, "ubuntu", SshAuthMethod.Password, "irrelevant"),
            options, new Progress<string>(), CancellationToken.None);
    }

    /// <summary>VM simulada: responde a los comandos según el estado de su runtime.</summary>
    private sealed class FakeVm(string runtime) : ISshClientFactory, ISshClient
    {
        public bool Present { get; set; }
        public bool PresentAfterInstall { get; init; } = true;
        public bool Usable { get; init; } = true;
        public int PackageExitCode { get; init; }
        public int InstallAttempts { get; private set; }
        public int UsabilityChecks { get; private set; }
        public List<string> Commands { get; } = [];
        public bool SatelliteTouched => Commands.Any(c =>
            c.Contains("aethra-sat", StringComparison.Ordinal) || c.Contains("/etc/aethra", StringComparison.Ordinal));

        public event EventHandler<SshHostKeyReceivedEventArgs>? HostKeyReceived;
        public ConnectionInfo ConnectionInfo { get; private set; } = null!;
        public bool IsConnected { get; private set; }

        public ISshClient CreateClient(ConnectionInfo connectionInfo)
        {
            ConnectionInfo = connectionInfo;
            return this;
        }

        public Task ConnectAsync(CancellationToken cancellationToken)
        {
            HostKeyReceived?.Invoke(this, new SshHostKeyReceivedEventArgs("ssh-ed25519", HostKey, 256));
            IsConnected = true;
            return Task.CompletedTask;
        }

        public ISshCommand CreateCommand(string commandText)
        {
            Commands.Add(commandText);
            return new Command(() => Respond(commandText));
        }

        private (string Out, string Err, int Exit) Respond(string command)
        {
            if (command == "uname -m")
            {
                return ("x86_64", "", 0);
            }
            if (command.StartsWith($"command -v {runtime} ", StringComparison.Ordinal))
            {
                return (Present ? "OK" : "MISSING", "", 0);
            }
            if (command.Contains("apt-get install", StringComparison.Ordinal))
            {
                InstallAttempts++;
                Present = PackageExitCode == 0 && PresentAfterInstall;
                return ("", PackageExitCode == 0 ? "" : "E: unable to locate package", PackageExitCode);
            }
            if (command.Contains($"{runtime} version", StringComparison.Ordinal)
                || command.Contains($"{runtime} info", StringComparison.Ordinal))
            {
                UsabilityChecks++;
                return Usable ? ("27.5.1", "", 0) : ("", "daemon not running", 1);
            }
            return ("", "", 0);
        }

        public void Disconnect() => IsConnected = false;
        public void Dispose() => Disconnect();
    }

    private sealed class Command(Func<(string Out, string Err, int Exit)> run) : ISshCommand
    {
        public TimeSpan CommandTimeout { get; set; }
        public string Error { get; private set; } = string.Empty;
        public int? ExitStatus { get; private set; }

        public string Execute()
        {
            var (stdout, stderr, exit) = run();
            Error = stderr;
            ExitStatus = exit;
            return stdout;
        }

        public void CancelAsync() { }
        public void Dispose() { }
    }

    private sealed class ConnectedRegistry : ISatelliteConnectionRegistry
    {
        public void Register(string vmId, string connectionId) { }
        public void Unregister(string vmId, string connectionId) { }
        public bool IsConnected(string vmId) => true;
        public string? GetConnectionId(string vmId) => "conn_1";
        public IReadOnlyCollection<string> ConnectedVmIds => ["vm_123"];
    }
}
