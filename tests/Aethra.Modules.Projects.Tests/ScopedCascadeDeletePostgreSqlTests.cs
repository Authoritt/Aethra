using System.Data.Common;
using Aethra.Modules.Projects.Domain.Clients;
using Aethra.Modules.Projects.Domain.EnvVars;
using Aethra.Modules.Projects.Domain.Instances;
using Aethra.Modules.Projects.Domain.Secrets;
using Aethra.Modules.Projects.Domain.Templates;
using Aethra.Modules.Projects.Infrastructure;
using Aethra.Modules.Projects.Infrastructure.Lookups;
using Aethra.Modules.Projects.UseCases.Clients.Commands;
using Aethra.Modules.Projects.UseCases.Instances.Commands;
using Aethra.Modules.Projects.UseCases.Projects.Commands;
using Aethra.Modules.Projects.UseCases.Templates.Commands;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Infrastructure.Outbox;
using Aethra.Shared.Kernel.Primitives;
using Aethra.Shared.Kernel.Time;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Aethra.Modules.Projects.Tests;

/// <summary>
/// Las env vars y los secretos no tienen FK con su dueño: estas pruebas fijan que ningún borrado los deja
/// huérfanos y que un fallo a mitad no borra nada (#106).
/// </summary>
[Collection(ProjectsPostgreSqlCollection.Name)]
public sealed class ScopedCascadeDeletePostgreSqlTests(ProjectsPostgreSqlFixture postgres)
{
    private const int PullRequest = 42;
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public enum Target { Project, Client, Template, Instance, Preview }

    [Theory]
    [InlineData(Target.Project)]
    [InlineData(Target.Client)]
    [InlineData(Target.Template)]
    [InlineData(Target.Instance)]
    [InlineData(Target.Preview)]
    public async Task Delete_removes_the_scoped_rows_of_the_deleted_graph_and_nothing_else(Target target)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var doomed = await SeedGraphAsync(connectionString, "doomed");
        var other = await SeedGraphAsync(connectionString, "other");

        await using (var db = ProjectsPostgreSqlFixture.CreateDbContext(connectionString))
        {
            await DeleteAsync(db, target, doomed);
        }

        string[] deletedScopes = target switch
        {
            Target.Project => [doomed.ProjectId, doomed.TemplateId, doomed.ClientId, doomed.InstanceId],
            Target.Client => [doomed.ClientId, doomed.InstanceId],
            Target.Template => [doomed.TemplateId, doomed.InstanceId],
            _ => [doomed.InstanceId],
        };
        var expected = doomed.Scopes.Concat(other.Scopes).Except(deletedScopes);

        await using var verify = ProjectsPostgreSqlFixture.CreateDbContext(connectionString);
        (await verify.EnvironmentVariables.Select(e => e.ScopeId).ToListAsync()).Should().BeEquivalentTo(expected);
        (await verify.Secrets.Select(s => s.ScopeId).ToListAsync()).Should().BeEquivalentTo(expected);
        (await verify.Instances.Select(i => i.Id).ToListAsync()).Select(i => i.ToString())
            .Should().BeEquivalentTo([other.InstanceId]);
        (await CleanupEventsAsync(verify)).Should().Be(1);
    }

    [Theory]
    [InlineData(Target.Project)]
    [InlineData(Target.Client)]
    [InlineData(Target.Template)]
    [InlineData(Target.Instance)]
    [InlineData(Target.Preview)]
    public async Task A_failure_before_commit_leaves_the_database_untouched(Target target)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var graph = await SeedGraphAsync(connectionString, "doomed");
        var failure = new FailOnCommit(new InvalidOperationException("fallo simulado"));

        await using (var db = ProjectsPostgreSqlFixture.CreateDbContext(connectionString, failure))
        {
            var act = () => DeleteAsync(db, target, graph);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("fallo simulado");
        }

        await using var verify = ProjectsPostgreSqlFixture.CreateDbContext(connectionString);
        (await verify.EnvironmentVariables.Select(e => e.ScopeId).ToListAsync()).Should().BeEquivalentTo(graph.Scopes);
        (await verify.Secrets.Select(s => s.ScopeId).ToListAsync()).Should().BeEquivalentTo(graph.Scopes);
        (await verify.Projects.CountAsync()).Should().Be(1);
        (await verify.Templates.CountAsync()).Should().Be(1);
        (await verify.Clients.CountAsync()).Should().Be(1);
        (await verify.Instances.CountAsync()).Should().Be(1);
        (await CleanupEventsAsync(verify)).Should().Be(0);
    }

    [Theory]
    [InlineData(Target.Project)]
    [InlineData(Target.Client)]
    [InlineData(Target.Template)]
    [InlineData(Target.Instance)]
    [InlineData(Target.Preview)]
    public async Task A_transient_failure_before_commit_is_retried_and_still_announces_the_cleanup_once(Target target)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var graph = await SeedGraphAsync(connectionString, "doomed");
        var failure = new FailOnCommit(new NpgsqlException("corte simulado", new TimeoutException()));

        await using (var db = ProjectsPostgreSqlFixture.CreateDbContext(connectionString, failure))
        {
            await DeleteAsync(db, target, graph);
        }

        failure.Attempts.Should().Be(2);
        await using var verify = ProjectsPostgreSqlFixture.CreateDbContext(connectionString);
        (await verify.Instances.CountAsync()).Should().Be(0);
        (await verify.Secrets.CountAsync(s => s.ScopeId == graph.InstanceId)).Should().Be(0);
        (await CleanupEventsAsync(verify)).Should().Be(1);
    }

    [Fact]
    public async Task A_transient_failure_while_saving_does_not_duplicate_the_cleanup_event()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var graph = await SeedGraphAsync(connectionString, "doomed");

        await using (var db = ProjectsPostgreSqlFixture.CreateDbContext(connectionString, new FailFirstSave()))
        {
            await DeleteAsync(db, Target.Project, graph);
        }

        await using var verify = ProjectsPostgreSqlFixture.CreateDbContext(connectionString);
        (await verify.Projects.CountAsync()).Should().Be(0);
        (await CleanupEventsAsync(verify)).Should().Be(1);
    }

    private static Task<int> CleanupEventsAsync(ProjectsDbContext db)
        => db.OutboxMessages.CountAsync(m => m.Type.Contains(nameof(InstanceRemovedIntegrationEvent)));

    private static async Task DeleteAsync(ProjectsDbContext db, Target target, Graph graph)
    {
        var clock = new FixedClock();
        var outbox = new EfOutboxWriter<ProjectsDbContext>(db);
        if (target == Target.Preview)
        {
            // El teardown no usa el pool de VMs ni el dominio base.
            var teardown = await new EfPreviewInstanceCoordinator(db, null!, null!, clock, outbox)
                .TeardownPreviewAsync(graph.TemplateId, PullRequest, CancellationToken.None);
            teardown.Status.Should().Be(PreviewTeardownStatus.Removed);
            return;
        }

        var result = target switch
        {
            Target.Project => await new DeleteProjectHandler(db, clock, outbox)
                .Handle(new DeleteProjectCommand(graph.ProjectId, Force: true), CancellationToken.None),
            Target.Client => await new DeleteClientHandler(db, clock, outbox)
                .Handle(new DeleteClientCommand(graph.ClientId, Force: true), CancellationToken.None),
            Target.Template => await new DeleteTemplateHandler(db, clock, outbox)
                .Handle(new DeleteTemplateCommand(graph.TemplateId, Force: true), CancellationToken.None),
            _ => await new DeleteInstanceHandler(db, clock, outbox)
                .Handle(new DeleteInstanceCommand(graph.InstanceId, ForceEphemeral: true), CancellationToken.None),
        };
        result.IsSuccess.Should().BeTrue();
    }

    private static async Task<Graph> SeedGraphAsync(string connectionString, string slug)
    {
        await using var db = ProjectsPostgreSqlFixture.CreateDbContext(connectionString);
        var project = Domain.Project.Create(Slug.Create(slug).Value, slug, Now);
        var template = Template.Create(
            project.Id,
            Slug.Create($"{slug}-web").Value,
            "Web",
            TemplateSource.Create(GitRepoUrl.Create("https://github.com/acme/web").Value, "main"),
            TemplateBuild.Nixpacks(),
            "secret",
            new PlainWebhookSecretCodec(),
            Now);
        var client = Client.Create(project.Id, $"{slug}-acme", "Acme", Now);
        var instance = Instance.Create(
            template.Id,
            client.Id,
            "preview",
            "vm_1",
            template.Slug.Value,
            client.Slug,
            null,
            null,
            null,
            autoDeployOnNewBuild: false,
            Now,
            trackedRef: $"refs/pull/{PullRequest}/head",
            isEphemeral: true);
        db.AddRange(project, template, client, instance);

        var graph = new Graph(
            project.Id.ToString(), template.Id.ToString(), client.Id.ToString(), instance.Id.ToString());
        EnvScopeType[] types = [EnvScopeType.Project, EnvScopeType.Template, EnvScopeType.Client, EnvScopeType.Instance];
        foreach (var (type, scopeId) in types.Zip(graph.Scopes))
        {
            db.EnvironmentVariables.Add(EnvironmentVariable.Create(type, scopeId, "PLAIN", "value", Now));
            db.Secrets.Add(Secret.Create(type, scopeId, "TOKEN", [1, 2, 3], Now));
        }

        await db.SaveChangesAsync();
        return graph;
    }

    private sealed record Graph(string ProjectId, string TemplateId, string ClientId, string InstanceId)
    {
        public string[] Scopes => [ProjectId, TemplateId, ClientId, InstanceId];
    }

    /// <summary>Falla el primer commit, cuando ya se ejecutaron todos los borrados.</summary>
    private sealed class FailOnCommit(Exception exception) : DbTransactionInterceptor
    {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
            => ++Attempts == 1 ? throw exception : ValueTask.FromResult(result);
    }

    private sealed class FailFirstSave : SaveChangesInterceptor
    {
        private bool _failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_failed)
            {
                return ValueTask.FromResult(result);
            }

            _failed = true;
            throw new NpgsqlException("corte simulado", new TimeoutException());
        }
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => Now;
    }

    private sealed class PlainWebhookSecretCodec : IWebhookSecretCodec
    {
        public byte[] Encode(string plainSecret) => System.Text.Encoding.UTF8.GetBytes(plainSecret);
        public string Decode(byte[] cipher) => System.Text.Encoding.UTF8.GetString(cipher);
    }
}
