using Aethra.Shared.Contracts.Containers;

namespace Aethra.Modules.Deployments.Rollout;

/// <summary>
/// <c>gh#51</c> — espera a que un conjunto de contenedores quede listo para recibir tráfico. La
/// comparten el rollout nativo, la verificación del rollback y <c>DeploymentOrchestrator</c>, que
/// antes tenían cada uno su bucle y no coincidían en qué era "sano".
/// </summary>
public static class ReadinessGate
{
    /// <param name="list">Listado de contenedores del runtime. Sus excepciones salen sin tocar.</param>
    /// <param name="delay">Espera entre consultas (<c>Task.Delay</c>; los tests la sustituyen).</param>
    public static async Task<RolloutHealthVerdict> WaitAsync(
        IReadOnlyCollection<string> containerNames,
        ReadinessWindow window,
        TimeSpan pollInterval,
        Func<CancellationToken, Task<IReadOnlyList<ContainerInfo>>> list,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken ct)
    {
        var verdict = ContainerHealthRules.EvaluateAll(containerNames, []);
        for (var waited = TimeSpan.Zero; window.ShouldKeepWaiting(verdict, waited); waited += pollInterval)
        {
            await delay(pollInterval, ct).ConfigureAwait(false);
            verdict = ContainerHealthRules.EvaluateAll(containerNames, await list(ct).ConfigureAwait(false));
        }
        return verdict;
    }
}
