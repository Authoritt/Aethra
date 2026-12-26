using System.Globalization;

namespace Aethra.Modules.Vms.Infrastructure.Connectivity;

/// <summary>
/// Cuánto silencio se tolera antes de dar por perdido a un satélite. Sección "Vms"
/// (env: <c>Vms__HeartbeatTimeoutSeconds</c>).
/// </summary>
public sealed class SatelliteHeartbeatOptions
{
    /// <summary>
    /// Se liga como texto: una env definida y vacía haría reventar al binder al convertir, y tumbaría
    /// el arranque. Vacío o ilegible = nadie pidió nada.
    /// </summary>
    public string? HeartbeatTimeoutSeconds { get; set; }

    /// <summary>
    /// 18 reportes perdidos al ritmo por defecto (cada 5 s). El margen no es para un latido suelto: el
    /// satélite reporta métricas y contenedores en el MISMO bucle, y el segundo puede tardar 30 s.
    /// </summary>
    public const int DefaultTimeoutSeconds = 90;

    /// <summary>Por debajo, un reporte de contenedores lento ya parecería una máquina muerta.</summary>
    public const int MinTimeoutSeconds = 45;

    public TimeSpan ResolveTimeout()
        => int.TryParse(HeartbeatTimeoutSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
           && seconds > 0
            ? TimeSpan.FromSeconds(Math.Max(seconds, MinTimeoutSeconds))
            : TimeSpan.FromSeconds(DefaultTimeoutSeconds);
}
