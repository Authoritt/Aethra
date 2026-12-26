namespace Aethra.Modules.Vms.Domain;

/// <summary>
/// Estado de conectividad de un satélite a su VM.
/// State machine:  Pending → Connected ↔ Disconnected.
/// "Pending" significa que se registró la VM pero el satélite nunca se conectó.
/// "Disconnected" cubre las dos formas de perderlo; el motivo del evento las distingue: el cierre de la
/// conexión que observa SignalR, o <c>heartbeat_timeout</c> cuando la VM deja de latir sin cerrarla.
/// De Disconnected se vuelve con un handshake o con un latido de la misma conexión.
/// </summary>
public enum VmStatus
{
    Pending = 0,
    Connected = 1,
    Disconnected = 2,
}
