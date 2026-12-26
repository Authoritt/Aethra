using Aethra.Shared.Contracts.Containers;

namespace Aethra.Modules.Deployments.Rollout;

/// <summary>Servicio candidato a recibir el healthcheck de la Instance: nombre y puerto interno.</summary>
public readonly record struct ReadinessCandidate(string ServiceName, int Port);

/// <summary>
/// A qué servicio le toca el healthcheck configurado en la Instance.
/// </summary>
/// <param name="ServiceName">Servicio que lo recibe; <c>null</c> si no hay healthcheck o no se pudo asignar.</param>
/// <param name="Healthcheck">Healthcheck ya normalizado; <c>null</c> si no se asigna a nadie.</param>
/// <param name="Warning">Motivo por el que un healthcheck configurado NO se aplica. Nunca queda mudo.</param>
public sealed record ReadinessAssignment(string? ServiceName, HealthcheckSpec? Healthcheck, string? Warning)
{
    /// <summary>Healthcheck que debe llevar el contenedor de <paramref name="serviceName"/> (o <c>null</c>).</summary>
    public HealthcheckSpec? For(string serviceName)
        => string.Equals(ServiceName, serviceName, StringComparison.Ordinal) ? Healthcheck : null;
}

/// <summary>
/// Cuánto se espera a que un rollout quede listo.
/// </summary>
/// <param name="Minimum">Espera que se concede siempre, sea cual sea el estado.</param>
/// <param name="Limit">
/// Tope absoluto. Entre <paramref name="Minimum"/> y <paramref name="Limit"/> solo se sigue esperando
/// mientras el runtime no haya dado veredicto (<c>health: starting</c>).
/// </param>
public sealed record ReadinessWindow(TimeSpan Minimum, TimeSpan Limit)
{
    /// <summary>
    /// ¿Merece la pena volver a mirar? Tras el mínimo solo si TODO lo que bloquea sigue arrancando:
    /// en cuanto un contenedor está caído o <c>unhealthy</c>, esperar a los demás no cambia el resultado.
    /// </summary>
    public bool ShouldKeepWaiting(RolloutHealthVerdict verdict, TimeSpan waited)
        => !verdict.AllHealthy
            && (waited < Minimum || (verdict.OnlyStarting && waited < Limit));
}

/// <summary>
/// <c>gh#51</c> — qué healthcheck se ejecuta en cada contenedor y cuánto se espera su veredicto.
/// Función pura, sin I/O: el runner nativo y <c>DeploymentOrchestrator</c> solo orquestan.
/// </summary>
public static class ReadinessRules
{
    /// <summary>Tope de cualquier espera: un período de gracia enorme no puede retener un deploy sin fin.</summary>
    public static readonly TimeSpan MaximumWait = TimeSpan.FromMinutes(10);

    // Valores que aplican Docker y Podman cuando la configuración no los fija.
    private const int RuntimeDefaultIntervalSeconds = 30;
    private const int RuntimeDefaultTimeoutSeconds = 30;
    private const int RuntimeDefaultRetries = 3;

    /// <summary>
    /// El healthcheck es UNO por Instance, pero un template puede tener varios servicios. Le toca al
    /// único servicio que hay, o al único cuyo puerto es el primario de la Instance (el que se enruta).
    /// Si no se puede decidir se devuelve un aviso: aplicarlo a todos tumbaría a los que no lo cumplen
    /// (un worker sin HTTP), y callarlo dejaría creer que se comprueba algo que nadie ejecuta.
    /// </summary>
    /// <param name="allServices">
    /// TODOS los servicios del template, no los filtrados por un deploy incremental: con el subconjunto,
    /// desplegar solo el worker lo convertiría en "el único servicio".
    /// </param>
    public static ReadinessAssignment Assign(
        HealthcheckSpec? configured, int? primaryPort, IReadOnlyList<ReadinessCandidate> allServices)
    {
        if (Normalize(configured) is not { } healthcheck)
        {
            return new ReadinessAssignment(null, null, null);
        }
        if (allServices.Count == 1)
        {
            return new ReadinessAssignment(allServices[0].ServiceName, healthcheck, null);
        }

        var matches = allServices.Where(s => s.Port == primaryPort).ToList();
        return matches.Count == 1
            ? new ReadinessAssignment(matches[0].ServiceName, healthcheck, null)
            : new ReadinessAssignment(null, null,
                "El healthcheck configurado en la instancia NO se aplica: el template tiene "
                + $"{allServices.Count} servicios y {matches.Count} usan el puerto primario de la instancia "
                + $"({primaryPort?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "sin puerto"}). "
                + "Fija como primer puerto de la instancia el del servicio que debe comprobarse.");
    }

    /// <summary>
    /// Deja <c>Test</c> en la forma que entiende el runtime. Docker no ejecuta nunca un comando sin
    /// prefijo (el contenedor se queda en <c>health: starting</c> para siempre) y en <c>CMD-SHELL</c>
    /// solo interpreta el primer argumento. Ambas formas ya se podían guardar.
    /// </summary>
    public static HealthcheckSpec? Normalize(HealthcheckSpec? healthcheck)
    {
        if (healthcheck is not { Test.Count: > 0 })
        {
            return null;
        }
        var test = healthcheck.Test;
        IReadOnlyList<string> normalized = test[0] switch
        {
            "NONE" => ["NONE"],
            "CMD" => test,
            "CMD-SHELL" => ["CMD-SHELL", string.Join(' ', test.Skip(1))],
            _ when test.Count == 1 => ["CMD-SHELL", test[0]],
            _ => ["CMD", .. test],
        };
        return healthcheck with { Test = normalized };
    }

    /// <summary>
    /// Ventana de espera para un conjunto de contenedores. Un elemento <c>null</c> es un contenedor sin
    /// healthcheck configurado: su imagen puede declarar uno propio, y entonces rigen los valores por
    /// defecto del runtime.
    /// </summary>
    public static ReadinessWindow WindowFor(IEnumerable<HealthcheckSpec?> healthchecks, TimeSpan minimum)
    {
        var limit = healthchecks.Select(TimeToVerdict).Append(minimum).Max();
        return new ReadinessWindow(minimum, limit < MaximumWait ? limit : MaximumWait);
    }

    /// <summary>
    /// Lo que puede tardar el runtime en declarar <c>unhealthy</c>: gracia, más todos los reintentos
    /// agotando su timeout, más un intervalo de margen.
    /// </summary>
    private static TimeSpan TimeToVerdict(HealthcheckSpec? healthcheck)
    {
        double interval = healthcheck?.IntervalSeconds ?? RuntimeDefaultIntervalSeconds;
        double timeout = healthcheck?.TimeoutSeconds ?? RuntimeDefaultTimeoutSeconds;
        double retries = healthcheck?.Retries ?? RuntimeDefaultRetries;
        double grace = healthcheck?.StartPeriodSeconds ?? 0;
        // En double y acotado antes de convertir: los enteros vienen del usuario y desbordarían.
        var seconds = grace + (retries * (interval + timeout)) + interval;
        return TimeSpan.FromSeconds(Math.Min(seconds, MaximumWait.TotalSeconds));
    }
}
