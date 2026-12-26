using System.Net.Sockets;
using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure.Security;
using Aethra.Shared.Contracts.Containers;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Aethra.Modules.Vms.Infrastructure.Provisioning;

/// <summary>
/// Implementación de <see cref="ISshProvisioner"/> usando SSH.NET (Renci).
///
/// Flow:
/// <list type="number">
/// <item>Conectar via SSH con timeout corto (30s) y verificación estricta de la clave de host.</item>
/// <item>Detectar arquitectura (<c>uname -m</c> → linux-x64 / linux-arm64).</item>
/// <item>Exigir Docker/Podman utilizable; si falta y <c>InstallContainerRuntime</c>, instalarlo
/// (apt-get o dnf según distro) y volver a comprobarlo. Si no, abortar antes de instalar nada.</item>
/// <item><c>curl</c> al endpoint <c>/api/satellite/binary?arch=...</c> del central.</item>
/// <item>Extraer en <c>/opt/aethra-satellite</c>, escribir un systemd unit, arrancar.</item>
/// <item>Polling hasta 60s al <see cref="ISatelliteConnectionRegistry"/> para verificar
/// que el satélite hizo handshake.</item>
/// </list>
/// </summary>
public sealed class RenciSshProvisioner(
    ISatelliteConnectionRegistry registry,
    ILogger<RenciSshProvisioner> logger,
    ISshClientFactory? clientFactory = null) : ISshProvisioner
{
    private readonly ISshClientFactory _clientFactory = clientFactory ?? new DefaultSshClientFactory();

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan VerifyHandshakeTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan VerifyPollInterval = TimeSpan.FromSeconds(2);

    public async Task<InstallResult> InstallSatelliteAsync(
        string vmId,
        SshCredentials credentials,
        InstallOptions options,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmId);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(progress);

        var validation = credentials.Validate();
        if (validation is not null)
        {
            return Fail(validation, $"Credenciales SSH inválidas: {validation}", progress);
        }

        ISshClient? client = null;
        try
        {
            progress.Report($"Conectando a {credentials.User}@{credentials.Host}:{credentials.Port}…");
            var connectionInfo = BuildConnectionInfo(credentials);
            client = _clientFactory.CreateClient(connectionInfo);

            string? presentedFingerprint = null;
            string? presentedKeyName = null;
            bool hostKeyMatched = false;
            bool hostKeyReceived = false;

            client.HostKeyReceived += (sender, e) =>
            {
                hostKeyReceived = true;
                presentedKeyName = e.HostKeyName;
                presentedFingerprint = SshHostKeyHelper.FormatFingerprint(e.HostKey);

                if (string.IsNullOrWhiteSpace(options.ExpectedHostKeyFingerprint))
                {
                    // GH-33: Sin huella confiable esperada/fijada, NO se confía ni se envían credenciales.
                    e.CanTrust = false;
                    hostKeyMatched = false;
                    return;
                }

                if (SshHostKeyHelper.FingerprintsMatch(options.ExpectedHostKeyFingerprint, presentedFingerprint))
                {
                    e.CanTrust = true;
                    hostKeyMatched = true;
                }
                else
                {
                    e.CanTrust = false;
                    hostKeyMatched = false;
                }
            };

            try
            {
                await client.ConnectAsync(cancellationToken);
            }
            catch (SshConnectionException ex)
            {
                if (hostKeyReceived && !hostKeyMatched)
                {
                    if (string.IsNullOrWhiteSpace(options.ExpectedHostKeyFingerprint))
                    {
                        return Fail("ssh_host_key_untrusted",
                            $"El host SSH presentó una clave '{presentedKeyName}' con huella '{presentedFingerprint}', pero no hay ninguna huella de host de confianza configurada ni proporcionada. Conexión rechazada por seguridad.", progress);
                    }

                    return Fail("ssh_host_key_mismatch",
                        $"ALERTA DE SEGURIDAD: La huella de host SSH no coincide con la esperada. Esperada: '{SshHostKeyHelper.CanonicalDisplay(options.ExpectedHostKeyFingerprint)}', presentada: '{presentedFingerprint}'. Posible ataque de intermediario (MITM) o clave regenerada.", progress);
                }

                return Fail("ssh_connect_failed", $"No se pudo conectar al host SSH: {ex.Message}", progress);
            }
            catch (SshAuthenticationException ex)
            {
                return Fail("ssh_auth_failed", $"Autenticación SSH falló: {ex.Message}", progress);
            }
            catch (SocketException ex)
            {
                return Fail("ssh_connect_failed", $"Socket error al conectar SSH: {ex.Message}", progress);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (hostKeyReceived && !hostKeyMatched)
                {
                    if (string.IsNullOrWhiteSpace(options.ExpectedHostKeyFingerprint))
                    {
                        return Fail("ssh_host_key_untrusted",
                            $"El host SSH presentó una clave '{presentedKeyName}' con huella '{presentedFingerprint}', pero no hay ninguna huella de host de confianza configurada ni proporcionada. Conexión rechazada por seguridad.", progress);
                    }

                    return Fail("ssh_host_key_mismatch",
                        $"ALERTA DE SEGURIDAD: La huella de host SSH no coincide con la esperada. Esperada: '{SshHostKeyHelper.CanonicalDisplay(options.ExpectedHostKeyFingerprint)}', presentada: '{presentedFingerprint}'. Posible ataque de intermediario (MITM) o clave regenerada.", progress);
                }

                return Fail("ssh_connect_failed", $"Error conectando SSH: {ex.Message}", progress);
            }

            if (!hostKeyMatched)
            {
                if (string.IsNullOrWhiteSpace(options.ExpectedHostKeyFingerprint))
                {
                    return Fail("ssh_host_key_untrusted",
                        $"El host SSH presentó una clave con huella '{presentedFingerprint}', pero no hay huella de confianza. Conexión rechazada.", progress);
                }

                return Fail("ssh_host_key_mismatch",
                    $"ALERTA DE SEGURIDAD: La huella de host SSH no coincide con la esperada. Esperada: '{SshHostKeyHelper.CanonicalDisplay(options.ExpectedHostKeyFingerprint)}', presentada: '{presentedFingerprint}'.", progress);
            }

            progress.Report($"SSH conectado. Clave de host verificada ({presentedKeyName}): {presentedFingerprint}");

            // 1. Detectar arch
            var (archOk, archResult) = await RunAsync(client, "uname -m", progress, cancellationToken);
            if (!archOk)
            {
                return Fail("ssh_command_failed", $"uname -m falló: {archResult}", progress);
            }
            var arch = archResult.Trim();
            var binArch = arch switch
            {
                "x86_64" => "linux-x64",
                "aarch64" => "linux-arm64",
                _ => null,
            };
            if (binArch is null)
            {
                return Fail("unsupported_arch", $"Arquitectura no soportada: {arch}", progress);
            }
            progress.Report($"Arquitectura detectada: {arch} → {binArch}");

            // 2. Preflight del runtime. Va ANTES de tocar nada en la VM: sin Docker/Podman utilizable
            // el satélite haría handshake igual y la instalación saldría en verde sobre un host que
            // no puede ejecutar ningún contenedor (GH-69).
            var runtime = string.IsNullOrWhiteSpace(options.ContainerRuntime) ? "docker" : options.ContainerRuntime;
            if (runtime is not ("docker" or "podman"))
            {
                return Fail("runtime_unsupported",
                    $"Runtime de contenedores no soportado: '{runtime}'. Use 'docker' o 'podman'.", progress);
            }
            if (!await IsRuntimePresentAsync(client, runtime, cancellationToken))
            {
                if (!options.InstallContainerRuntime)
                {
                    return Fail("runtime_missing",
                        $"{runtime} no está instalado en la VM y no se pidió instalarlo. Instálelo en la VM o reintente con installContainerRuntime=true.",
                        progress);
                }

                progress.Report($"{runtime} no encontrado. Intentando instalar…");
                var pkgCmd = BuildInstallRuntimeCommand(runtime);
                var (instOk, instLog) = await RunAsync(client, pkgCmd, progress, cancellationToken);
                if (!instOk)
                {
                    return Fail("runtime_install_failed",
                        $"No se pudo instalar {runtime}: {instLog}", progress);
                }
                // El gestor de paquetes puede salir con 0 sin dejar el ejecutable (paquete de otro nombre).
                if (!await IsRuntimePresentAsync(client, runtime, cancellationToken))
                {
                    return Fail("runtime_install_failed",
                        $"La instalación de {runtime} terminó sin error, pero el ejecutable sigue sin aparecer en la VM.",
                        progress);
                }
                progress.Report($"{runtime} instalado.");
            }

            var (usable, usableLog) = await RunAsync(client, BuildRuntimeUsabilityCommand(runtime), progress,
                cancellationToken);
            if (!usable)
            {
                return Fail("runtime_unusable",
                    $"{runtime} está instalado pero no responde: {usableLog.Trim()}. Verifique en la VM que el servicio esté arrancado (sudo {runtime} info).",
                    progress);
            }
            progress.Report($"{runtime} operativo, versión {usableLog.Trim()}.");

            // 3. Descargar binario
            var downloadUrl = $"{options.CentralUrl.TrimEnd('/')}/api/satellite/binary?arch={binArch}";
            progress.Report($"Descargando satélite desde {downloadUrl}…");
            var (dlOk, dlLog) = await RunAsync(client,
                $"sudo -n curl -fL -o /tmp/aethra-sat.tar.gz '{downloadUrl}'",
                progress, cancellationToken);
            if (!dlOk)
            {
                return Fail("binary_download_failed", $"Curl falló: {dlLog}", progress);
            }

            // 4. Extraer + systemd unit
            progress.Report("Extrayendo binario en /opt/aethra-satellite…");
            var (extOk, extLog) = await RunAsync(client,
                "sudo -n mkdir -p /opt/aethra-satellite && sudo -n tar -xzf /tmp/aethra-sat.tar.gz -C /opt/aethra-satellite && sudo -n chmod +x /opt/aethra-satellite/Aethra.Satellite",
                progress, cancellationToken);
            if (!extOk)
            {
                return Fail("extract_failed", $"tar/chmod falló: {extLog}", progress);
            }

            // El token va a un fichero aparte, creado con permisos restrictivos ANTES de que exista
            // la unit que lo referencia. Se usa `install -m 600` y no `tee` seguido de `chmod`
            // porque crea el fichero YA con sus permisos: la secuencia tee+chmod deja una ventana,
            // por breve que sea, en la que el secreto es legible por cualquier usuario de la máquina.
            progress.Report($"Escribiendo el token en {TokenEnvFilePath} (solo root)…");
            // Salto de línea explícito y en estilo Unix: el destino es systemd en Linux, no la
            // máquina donde corre el central.
            var tokenLine = $"AETHRA_SATELLITE_TOKEN={options.TokenPlaintext}\n";
            var tokenB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(tokenLine));
            var (tokenOk, tokenLog) = await RunAsync(client,
                "sudo -n mkdir -p /etc/aethra && " +
                $"echo '{tokenB64}' | base64 -d | sudo -n install -m 600 -o root -g root /dev/stdin {TokenEnvFilePath}",
                progress, cancellationToken);
            if (!tokenOk)
            {
                return Fail("token_write_failed", $"Escribir el fichero de token fallo: {tokenLog}", progress);
            }

            progress.Report("Escribiendo systemd unit en /etc/systemd/system/aethra-satellite.service…");
            var unit = BuildSystemdUnit(options);
            // tee escribe via stdin. Hacemos un base64 encode para evitar problemas de escape.
            var unitB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(unit));
            var (unitOk, unitLog) = await RunAsync(client,
                $"echo '{unitB64}' | base64 -d | sudo -n tee /etc/systemd/system/aethra-satellite.service >/dev/null",
                progress, cancellationToken);
            if (!unitOk)
            {
                return Fail("systemd_write_failed", $"Escribir unit falló: {unitLog}", progress);
            }

            progress.Report("systemctl daemon-reload && enable --now aethra-satellite…");
            var (svcOk, svcLog) = await RunAsync(client,
                "sudo -n systemctl daemon-reload && sudo -n systemctl enable --now aethra-satellite",
                progress, cancellationToken);
            if (!svcOk)
            {
                return Fail("systemd_start_failed", $"systemctl falló: {svcLog}", progress);
            }

            progress.Report("Servicio arrancado. Esperando handshake del satélite…");

            // 5. Verificar handshake
            var verified = await WaitForHandshakeAsync(vmId, progress, cancellationToken);
            if (!verified)
            {
                // Intentamos capturar journalctl para diagnóstico.
                var journal = await ExecuteAsync(client,
                    "sudo -n journalctl -u aethra-satellite --no-pager -n 40 2>/dev/null || true",
                    cancellationToken);
                progress.Report("Últimas líneas de journalctl (debug):");
                foreach (var line in journal.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    progress.Report(line);
                }
                return Fail("handshake_timeout",
                    "El satélite arrancó pero no se conectó al central en 60s.", progress);
            }

            progress.Report("Satélite conectado y registrado. Instalación completa.");
            return new InstallResult(Success: true, ErrorCode: null, ErrorMessage: null, Log: string.Empty, VerifiedHostKeyFingerprint: presentedFingerprint);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Provisioner SSH falló inesperadamente para VM {VmId}", vmId);
            return Fail("provisioner_unexpected", $"Error inesperado: {ex.Message}", progress);
        }
        finally
        {
            try
            {
                client?.Disconnect();
            }
            catch { /* swallow */ }
            client?.Dispose();
        }
    }

    private static ConnectionInfo BuildConnectionInfo(SshCredentials creds)
    {
        AuthenticationMethod auth = creds.AuthMethod switch
        {
            SshAuthMethod.Password => new PasswordAuthenticationMethod(creds.User, creds.Value),
            SshAuthMethod.Key => BuildKeyAuth(creds),
            _ => throw new InvalidOperationException($"Auth method no soportado: {creds.AuthMethod}"),
        };
        return new ConnectionInfo(creds.Host, creds.Port, creds.User, auth)
        {
            Timeout = ConnectTimeout,
        };
    }

    private static PrivateKeyAuthenticationMethod BuildKeyAuth(SshCredentials creds)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(creds.Value));
        var keyFile = new PrivateKeyFile(stream);
        return new PrivateKeyAuthenticationMethod(creds.User, keyFile);
    }

    private async Task<(bool Success, string Log)> RunAsync(ISshClient client, string command,
        IProgress<string> progress, CancellationToken cancellationToken)
    {
        progress.Report($"$ {Trim(command)}");
        var (stdout, stderr, exit) = await ExecuteRawAsync(client, command, cancellationToken);
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                progress.Report(line);
            }
        }
        if (exit != 0)
        {
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                foreach (var line in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    progress.Report($"stderr: {line}");
                }
            }
            return (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        return (true, stdout);
    }

    private static async Task<(string StdOut, string StdErr, int ExitCode)> ExecuteRawAsync(
        ISshClient client, string command, CancellationToken cancellationToken)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = CommandTimeout;
        await using (cancellationToken.Register(() =>
        {
            try { cmd.CancelAsync(); } catch { /* swallow */ }
        }))
        {
            var result = await Task.Run(() => cmd.Execute(), cancellationToken);
            return (result ?? string.Empty, cmd.Error ?? string.Empty, cmd.ExitStatus ?? -1);
        }
    }

    private static async Task<(string StdOut, string StdErr, int ExitCode)> ExecuteAsync(
        ISshClient client, string command, CancellationToken cancellationToken)
        => await ExecuteRawAsync(client, command, cancellationToken);

    private async Task<bool> WaitForHandshakeAsync(string vmId, IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + VerifyHandshakeTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (registry.IsConnected(vmId))
            {
                return true;
            }
            progress.Report("Esperando handshake…");
            try
            {
                await Task.Delay(VerifyPollInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }

    private static async Task<bool> IsRuntimePresentAsync(ISshClient client, string runtime,
        CancellationToken cancellationToken)
    {
        var check = await ExecuteAsync(client,
            $"command -v {runtime} >/dev/null 2>&1 && echo OK || echo MISSING", cancellationToken);
        return check.StdOut.Contains("OK", StringComparison.Ordinal);
    }

    /// <summary>
    /// Comprueba que el runtime RESPONDE, no solo que el ejecutable existe. Corre como root porque así
    /// corre el satélite. <c>docker version</c> pidiendo el dato del servidor falla si el daemon no
    /// contesta; podman no tiene daemon y es <c>info</c> quien ejercita su almacenamiento. El
    /// <c>timeout</c> evita que un daemon colgado consuma el plazo entero de la instalación.
    /// </summary>
    private static string BuildRuntimeUsabilityCommand(string runtime)
        => runtime == "podman"
            ? "sudo -n timeout 30 podman info --format '{{.Version.Version}}'"
            : "sudo -n timeout 30 docker version --format '{{.Server.Version}}'";

    private static string BuildInstallRuntimeCommand(string runtime)
    {
        // Detect package manager y arma el comando inline. Soportamos:
        // - apt (Debian/Ubuntu) → docker.io o podman
        // - dnf (RHEL/Fedora) → docker / podman
        var pkg = runtime == "podman" ? "podman" : "docker.io";
        var pkgDnf = runtime == "podman" ? "podman" : "docker";
        // Una sola línea bash con fallback.
        return $"if command -v apt-get >/dev/null 2>&1; then " +
               $"  sudo -n apt-get update && sudo -n DEBIAN_FRONTEND=noninteractive apt-get install -y {pkg}; " +
               $"elif command -v dnf >/dev/null 2>&1; then " +
               $"  sudo -n dnf install -y {pkgDnf}; " +
               $"else echo \"No package manager soportado (apt-get/dnf).\" >&2 && exit 1; fi && " +
               $"sudo -n systemctl enable --now {runtime}";
    }

    /// <summary>
    /// Ruta del fichero de entorno que guarda el token de enrolamiento.
    ///
    /// <para>El token NO va en la unit. Una unit de systemd es un artefacto de configuracion, no un
    /// almacen de secretos: se lee sin privilegios especiales con , aparece en
    /// diagnosticos y en cualquier copia de /etc, y sobrevive al enrolamiento. Un token de satelite
    /// autoriza a registrarse contra el plano de control, asi que filtrarlo por ahi es entregar la
    /// llave con la puerta.</para>
    /// </summary>
    private const string TokenEnvFilePath = "/etc/aethra/satellite.env";

    private static string BuildSystemdUnit(InstallOptions opts)
    {
        // Heredoc-style. Escapamos las comillas con interpolation.
        return $"""
            [Unit]
            Description=Aethra Satellite
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            ExecStart=/opt/aethra-satellite/Aethra.Satellite
            Environment=AETHRA_CENTRAL_URL={opts.CentralUrl}
            Environment=Satellite__ContainerRuntime={opts.ContainerRuntime}
            EnvironmentFile={TokenEnvFilePath}
            Restart=always
            RestartSec=5

            [Install]
            WantedBy=multi-user.target

            """;
    }

    private static InstallResult Fail(string code, string message, IProgress<string> progress)
    {
        progress.Report($"FAILED: {code} — {message}");
        return new InstallResult(false, code, message, string.Empty);
    }

    private static string Trim(string cmd) => cmd.Length > 240 ? cmd[..240] + "…" : cmd;
}
