using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PorygonBot.Application;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Members;
using PorygonBot.Application.Sync;
using PorygonBot.Bot.Discord;
using PorygonBot.Bot.Discord.Modules;
using PorygonBot.Domain;
using PorygonBot.Infrastructure;
using PorygonBot.Infrastructure.Persistence;

namespace PorygonBot.Tests;

public class CompositionTests
{
    [Fact]
    public async Task Upgrading_an_existing_database_keeps_guilds_events_and_posts()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync("20261006175819_InitialCreate");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO GuildConfigurations (GuildId, EventChannelId, Country, Regions, IncludeChallenges, IncludeCups, LookAheadDays, Enabled, RadiusUnit, CreatedAt, UpdatedAt)
            VALUES (111, 222, 'US', '["Texas"]', 1, 1, 30, 1, 'Miles', '2026-10-01 00:00:00', '2026-10-01 00:00:00');
            INSERT INTO Events (Id, Source, SourceEventId, Name, Game, EventType, Status, StartDateTime, Country, FirstSeenAt, LastSeenAt, LastModifiedAt)
            VALUES ('6f9619ff-8b86-d011-b42d-00c04fc964ff', 'pokedata', '26-10-000001', 'Cup', 'TCG', 'Cup', 'Active', '2026-10-20 00:00:00', 'US', '2026-10-01 00:00:00', '2026-10-01 00:00:00', '2026-10-01 00:00:00');
            INSERT INTO GuildEventMessages (Id, GuildId, EventId, ChannelId, MessageId, CreatedAt, LastUpdatedAt)
            VALUES ('7f9619ff-8b86-d011-b42d-00c04fc964ff', 111, '6f9619ff-8b86-d011-b42d-00c04fc964ff', 222, 999, '2026-10-01 00:00:00', '2026-10-01 00:00:00');
            """);

        await migrator.MigrateAsync();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var guild = await db.GuildConfigurations.SingleAsync();
        Assert.Equal(["Texas"], guild.Regions);
        Assert.Null(guild.LastSyncedAt);
        var pokemonEvent = await db.Events.SingleAsync();
        Assert.Equal(0, pokemonEvent.MissingCount);
        Assert.Null(pokemonEvent.MissingSince);
        var message = await db.GuildEventMessages.SingleAsync();
        Assert.Equal(999UL, message.MessageId);
        Assert.Equal(0, message.LayoutVersion); // re-rendered with the current layout on the next sync
        Assert.Empty(await db.GuildMembers.ToListAsync());
        Assert.Empty(await db.DatasetSyncStates.ToListAsync());
    }

    private static ServiceProvider BuildServices() =>
        new ServiceCollection()
            .AddLogging()
            .AddApplication()
            .AddInfrastructure(new ConfigurationBuilder().Build(), ":memory:")
            .AddSingleton<Application.Publishing.IEventMessagePublisher, FakePublisher>()
            .AddSingleton<UserCooldown>()
            .AddSingleton<Bot.Workers.SyncTrigger>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    [Fact]
    public async Task Events_details_command_has_only_an_autocompleted_event()
    {
        await using var provider = BuildServices();
        using var scope = provider.CreateScope();
        using var client = new DiscordSocketClient();
        using var interactions = new InteractionService(client);
        await interactions.AddModuleAsync<EventsModule>(scope.ServiceProvider);

        var details = Assert.Single(interactions.SlashCommands, c => c.Name == "details");
        var eventOption = Assert.Single(details.Parameters);
        Assert.Equal("event", eventOption.Name);
        Assert.True(eventOption.IsAutocomplete);
        Assert.True(eventOption.IsRequired);
    }

    [Theory]
    [InlineData("upcoming")]
    [InlineData("mine")]
    [InlineData("near")]
    public async Task Events_commands_have_an_optional_type_filter_defaulting_to_all(string command)
    {
        await using var provider = BuildServices();
        using var scope = provider.CreateScope();
        using var client = new DiscordSocketClient();
        using var interactions = new InteractionService(client);
        await interactions.AddModuleAsync<EventsModule>(scope.ServiceProvider);

        var slash = Assert.Single(interactions.SlashCommands, c => c.Name == command);
        var type = Assert.Single(slash.Parameters, p => p.Name == EventsModule.TypeOption);
        Assert.False(type.IsRequired);
        Assert.Equal(EventTypeFilter.All, type.DefaultValue);
    }

    [Fact]
    public async Task Events_commands_are_one_group_open_to_everyone()
    {
        await using var provider = BuildServices();
        using var scope = provider.CreateScope();
        using var client = new DiscordSocketClient();
        using var interactions = new InteractionService(client);
        var module = await interactions.AddModuleAsync<EventsModule>(scope.ServiceProvider);

        Assert.Equal("events", module.SlashGroupName);
        Assert.Null(module.DefaultMemberPermissions);
        Assert.All(module.SlashCommands, c => Assert.Null(c.DefaultMemberPermissions));
        Assert.Equal(["add", "cancel", "details", "edit", "mine", "near", "upcoming"], module.SlashCommands.Select(c => c.Name).Order());
        Assert.Empty(module.Preconditions);
        Assert.All(module.SlashCommands, c => Assert.Empty(c.Preconditions));

        var edit = module.SlashCommands.Single(c => c.Name == "edit");
        Assert.Equal(["event"], edit.Parameters.Where(p => p.IsRequired).Select(p => p.Name));
        Assert.Equal(["link", "capacity", "registration"], edit.Parameters.Skip(1).Take(3).Select(p => p.Name));
        Assert.All(edit.Parameters, p => Assert.True(p.Description.Length <= 100));
        Assert.All(module.SlashCommands, c => Assert.True(c.Description.Length <= 100));

        var add = module.SlashCommands.Single(c => c.Name == "add");
        Assert.Equal(["name", "category", "date", "time", "venue"], add.Parameters.Where(p => p.IsRequired).Select(p => p.Name));
        Assert.All(add.Parameters, p => Assert.True(p.Description.Length <= 100));
    }

    [Fact]
    public void Services_resolve_with_default_configuration()
    {
        using var provider = BuildServices();
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<GuildMemberService>());

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<EventCacheService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<EventSyncService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<EventCacheDiagnosticsService>());

        var options = provider.GetRequiredService<IOptions<EventCacheOptions>>().Value;
        Assert.Equal(TimeSpan.FromHours(6), options.RefreshInterval);
        Assert.Equal(2, options.MissingEventThreshold);
    }

    [Fact]
    public void Invalid_cache_options_are_rejected()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PokeData:RefreshInterval"] = "00:01:00" })
            .Build();
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddApplication()
            .AddInfrastructure(configuration, ":memory:")
            .BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<EventCacheOptions>>().Value);
    }
}
