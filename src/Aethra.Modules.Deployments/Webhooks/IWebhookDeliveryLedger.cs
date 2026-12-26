namespace Aethra.Modules.Deployments.Webhooks;

public enum WebhookDeliveryStatus
{
    /// <summary>Entrega nueva: queda reservada para quien la pidió.</summary>
    Fresh,

    /// <summary>La MISMA entrega (id y cuerpo) ya se procesó o se está procesando.</summary>
    AlreadyReceived,

    /// <summary>Cuerpo ya aceptado bajo otro id, o id ya usado con otro cuerpo: reenvío sospechoso.</summary>
    Replay,
}

public readonly record struct WebhookDeliveryClaim(Guid Id, WebhookDeliveryStatus Status);

/// <summary>
/// Registro de entregas del webhook de git (OT-012 H3, #96): lo que impide que una entrega repetida
/// lance otro build, otro redeploy o reviva un cuerpo firmado capturado.
///
/// La firma de GitHub cubre SOLO el cuerpo: no lleva timestamp ni nonce, y <c>X-GitHub-Delivery</c> no
/// está firmada. Por eso cada entrega se recuerda por su id Y por el SHA-256 del cuerpo, que es lo que
/// quien reenvía no puede cambiar. Ambas claves van acotadas al Template autenticado: dos Templates
/// del mismo repo+rama reciben el MISMO cuerpo por dos webhooks distintos.
///
/// Se consulta solo DESPUÉS de validar la firma: un anónimo no puede gastar ids de entregas reales.
/// </summary>
public interface IWebhookDeliveryLedger
{
    /// <summary>
    /// Reserva la entrega para este Template. La reserva dura poco: si el proceso muere antes de
    /// <see cref="CompleteAsync"/>, caduca y un «Redeliver» de GitHub vuelve a entrar.
    /// </summary>
    Task<WebhookDeliveryClaim> ClaimAsync(string templateId, string? deliveryId, byte[] body, CancellationToken ct);

    /// <summary>Los efectos ya se lanzaron: la entrega queda recordada toda la ventana de retención.</summary>
    Task CompleteAsync(Guid claimId);

    /// <summary>El procesamiento falló: se olvida la entrega para que el reintento no se tome por repetida.</summary>
    Task ReleaseAsync(Guid claimId);
}
