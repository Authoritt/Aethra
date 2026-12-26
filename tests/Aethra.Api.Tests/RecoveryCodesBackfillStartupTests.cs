using Aethra.Api.Bootstrap;
using Aethra.Modules.Identity.Domain;
using Aethra.Modules.Identity.Domain.Totp;
using Aethra.Modules.Identity.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aethra.Api.Tests;

/// <summary>
/// GH #134 — el backfill de recovery codes corre una vez por arranque, con o sin migraciones en proceso,
/// detras de su propia bandera.
/// </summary>
public sealed class RecoveryCodesBackfillStartupTests(ApiPostgreSqlFixture postgres) : IClassFixture<ApiPostgreSqlFixture>
{
    [Fact]
    public void Flag_defaults_to_true_and_can_be_turned_off()
    {
        MigrationsBootstrap.ShouldApplyRecoveryCodesBackfill(new ConfigurationBuilder().Build()).Should().BeTrue();

        var off = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Aethra:RecoveryCodesBackfillOnStart"] = "false" })
            .Build();
        MigrationsBootstrap.ShouldApplyRecoveryCodesBackfill(off).Should().BeFalse();
    }

    [Theory]
    [InlineData("true", 1)]
    [InlineData("false", 0)]
    public void Startup_without_in_process_migrations_honours_the_flag(string flag, int expectedRuns)
    {
        var step = new CountingStep();
        using var factory = new BackfillFactory(flag, applyMigrations: false, step: step);
        using var client = factory.CreateClient();

        step.Runs.Should().Be(expectedRuns);
    }

    [Fact]
    public async Task Startup_with_in_process_migrations_runs_it_once_and_external_migrations_still_backfill()
    {
        var connection = await postgres.CreateDatabaseAsync();
        UserId userId;

        // 1. Primer arranque: crea el esquema. Despues se siembra un usuario con codigos legacy.
        using (var setup = new BackfillFactory("false", applyMigrations: true, connection: connection))
        {
            using var client = setup.CreateClient();
            userId = await SeedLegacyUserAsync(setup.Services);
        }

        // 2. Migraciones en proceso + paso sustituido por un contador: exactamente una llamada, y nada mas
        // toco los codigos (una segunda ruta de backfill dentro de las migraciones los habria convertido).
        var step = new CountingStep();
        using (var inProcess = new BackfillFactory("true", applyMigrations: true, connection: connection, step: step))
        {
            using var client = inProcess.CreateClient();
            step.Runs.Should().Be(1);
            (await AreCodesHashedAsync(inProcess.Services, userId)).Should().BeFalse();
        }

        // 3. Migraciones externas (bandera apagada) + paso REAL: los codigos legacy quedan como hash.
        using (var external = new BackfillFactory("true", applyMigrations: false, connection: connection))
        {
            using var client = external.CreateClient();
            (await AreCodesHashedAsync(external.Services, userId)).Should().BeTrue();
        }
    }

    private static async Task<UserId> SeedLegacyUserAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var codec = scope.ServiceProvider.GetRequiredService<ITotpSecretCodec>();
        var now = DateTimeOffset.UtcNow;
        var user = User.Create("legacy@example.com", [1], "Legacy", now);
        user.BeginTotpEnrollment(codec.Protect([1, 2, 3, 4]), now);
        user.CompleteTotpEnrollment(codec.Protect(RecoveryCodes.Pack(["ABCD2345", "EFGH6789"])), now);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static async Task<bool> AreCodesHashedAsync(IServiceProvider services, UserId userId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        return RecoveryCodes.IsHashed(user.TotpRecoveryCodesCipher);
    }

    private sealed class CountingStep : IRecoveryCodesBackfillStep
    {
        public int Runs { get; private set; }

        public Task ExecuteAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        {
            Runs++;
            return Task.CompletedTask;
        }
    }

    private sealed class BackfillFactory(
        string flag, bool applyMigrations, string? connection = null, CountingStep? step = null) : AethraApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Aethra:RecoveryCodesBackfillOnStart", flag);
            builder.UseSetting("Aethra:ApplyMigrationsOnStart", applyMigrations ? "true" : "false");
            if (connection is not null)
            {
                builder.UseSetting("ConnectionStrings:Aethra", connection);
            }
            if (step is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton<IRecoveryCodesBackfillStep>(step));
            }
        }
    }
}
