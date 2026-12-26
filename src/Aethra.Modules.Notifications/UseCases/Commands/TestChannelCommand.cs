using System.Text.Json;
using Aethra.Modules.Notifications.Domain;
using Aethra.Modules.Notifications.Infrastructure;
using Aethra.Modules.Notifications.Infrastructure.Dispatch;
using Aethra.Modules.Notifications.UseCases.Dtos;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Ids;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Notifications.UseCases.Commands;

public sealed record TestChannelCommand(string ChannelId) : ICommand<TestChannelResultDto>;

internal sealed class TestChannelHandler(
    NotificationsDbContext db,
    NotificationDispatcher dispatcher,
    IClock clock)
    : ICommandHandler<TestChannelCommand, TestChannelResultDto>
{
    public async Task<Result<TestChannelResultDto>> Handle(TestChannelCommand request, CancellationToken cancellationToken)
    {
        if (!AethraId.TryParse(request.ChannelId, out var parsed) || parsed.Value.Prefix != "nch")
        {
            return Error.Validation("channel.invalid_id", $"ChannelId invalido: '{request.ChannelId}'.");
        }
        var id = new NotificationChannelId(parsed.Value);
        var channel = await db.NotificationChannels.FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (channel is null)
        {
            return Error.NotFound("channel.not_found", $"Canal '{request.ChannelId}' no existe.");
        }

        var payload = JsonSerializer.Serialize(new
        {
            test = true,
            message = "Aethra test notification",
            sent_at = clock.UtcNow,
        });
        var delivery = NotificationDelivery.Queue(channel.Id, "test", payload, clock.UtcNow);

        // Persistimos primero, ya reservada: deja traza en el historial y evita que el poller la tome
        // como Pending y la envíe a la vez que este intento directo (GH-64).
        delivery.BeginSending(clock.UtcNow + NotificationDispatcher.SendLease);
        db.NotificationDeliveries.Add(delivery);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Intento directo, sin esperar al poll del dispatcher BackgroundService. Desde aquí no se usa el
        // token de la petición: si el cliente se va, el envío y su resultado deben quedar registrados.
        var (ok, error) = await dispatcher.TryDeliverOneAsync(delivery, channel, CancellationToken.None)
            .ConfigureAwait(false);
        var now = clock.UtcNow;
        if (ok)
        {
            delivery.MarkSent(now);
            channel.MarkDelivered(now);
        }
        else
        {
            delivery.MarkPermanentlyFailed(error ?? "unknown", now);
        }
        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

        return new TestChannelResultDto(ok, error, now);
    }
}
