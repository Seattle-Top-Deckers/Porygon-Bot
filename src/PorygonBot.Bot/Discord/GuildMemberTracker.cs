using Discord;
using Discord.WebSocket;
using PorygonBot.Application.Members;

namespace PorygonBot.Bot.Discord;

/// <summary>
/// Keeps stored member names current and applies the leave rule from Discord member events.
/// Needs the privileged Server Members intent. On every fresh connection it downloads each server's member list
/// and catches up on changes missed while offline, because Discord does not replay them.
/// </summary>
public sealed class GuildMemberTracker(
    DiscordSocketClient client,
    IServiceScopeFactory scopeFactory,
    ILogger<GuildMemberTracker> logger) : IHostedService
{
    private readonly SemaphoreSlim _reconcileLock = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        client.Ready += OnReadyAsync;
        client.GuildMemberUpdated += OnMemberUpdatedAsync;
        client.UserJoined += OnUserJoinedAsync;
        client.UserLeft += OnUserLeftAsync;
        client.UserUpdated += OnUserUpdatedAsync;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        client.Ready -= OnReadyAsync;
        client.GuildMemberUpdated -= OnMemberUpdatedAsync;
        client.UserJoined -= OnUserJoinedAsync;
        client.UserLeft -= OnUserLeftAsync;
        client.UserUpdated -= OnUserUpdatedAsync;
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    // Gateway handlers must return quickly: run the work in the background.
    private Task OnReadyAsync() => Background("member catch-up", ReconcileAllAsync);

    private Task OnMemberUpdatedAsync(Cacheable<SocketGuildUser, ulong> before, SocketGuildUser after) =>
        Background("member update", (members, ct) =>
            members.UpdateIfTrackedAsync(after.Guild.Id, after.Id, after.DisplayName, ct));

    private Task OnUserJoinedAsync(SocketGuildUser user) =>
        Background("member join", (members, ct) =>
            members.UpdateIfTrackedAsync(user.Guild.Id, user.Id, user.DisplayName, ct));

    private Task OnUserLeftAsync(SocketGuild guild, SocketUser user) =>
        Background("member leave", (members, ct) =>
            members.MemberLeftAsync(guild.Id, user.Id, user.GlobalName ?? user.Username, ct));

    /// <summary>A global name change also changes the display name in servers where the member has no nickname.</summary>
    private Task OnUserUpdatedAsync(SocketUser before, SocketUser after) =>
        Background("user update", async (members, ct) =>
        {
            foreach (var guild in after.MutualGuilds)
            {
                var member = guild.GetUser(after.Id);
                if (member is not null) await members.UpdateIfTrackedAsync(guild.Id, member.Id, member.DisplayName, ct);
            }
        });

    private async Task ReconcileAllAsync(GuildMemberService members, CancellationToken cancellationToken)
    {
        // Ready fires again after every reconnect that cannot resume; never run two catch-ups at once.
        await _reconcileLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var guild in client.Guilds)
            {
                try
                {
                    await ReconcileGuildAsync(members, guild, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Member catch-up failed for guild {GuildId}", guild.Id);
                }
            }
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    private async Task ReconcileGuildAsync(GuildMemberService members, SocketGuild guild, CancellationToken cancellationToken)
    {
        var tracked = await members.GetTrackedUserIdsAsync(guild.Id, cancellationToken);
        if (tracked.Count == 0) return;

        await guild.DownloadUsersAsync();
        if (!guild.HasAllMembers)
        {
            // A partial list would make present members look like they left. Skip until the next connection.
            logger.LogWarning("Skipping member catch-up for guild {GuildId}: member list incomplete", guild.Id);
            return;
        }

        var current = guild.Users.ToDictionary(u => u.Id, u => u.DisplayName);
        var result = await members.ReconcileGuildAsync(guild.Id, current, cancellationToken);

        logger.LogInformation(
            "Member catch-up for guild {GuildId}: {Updated} name(s) updated, {Departed} departed member(s), {PostsUpdated} post(s) refreshed",
            guild.Id, result.Updated, result.Departed, result.PostsUpdated);
    }

    private Task Background(string operation, Func<GuildMemberService, CancellationToken, Task> work)
    {
        var cancellationToken = _stopping.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await work(scope.ServiceProvider.GetRequiredService<GuildMemberService>(), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to handle {Operation}", operation);
            }
        }, cancellationToken);

        return Task.CompletedTask;
    }
}
