using Microsoft.Extensions.Configuration;
using PorygonBot.Bot;

namespace PorygonBot.Tests;

public class BotOptionsTests
{
    private static BotOptions Load(string? commandGuildIds)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DISCORD_TOKEN"] = "test-token",
                ["DISCORD_COMMAND_GUILD_ID"] = commandGuildIds,
            })
            .Build();
        return BotOptions.FromConfiguration(configuration);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" , ,")]
    public void Empty_guild_list_registers_globally(string? value)
    {
        Assert.Empty(Load(value).CommandGuildIds);
    }

    [Fact]
    public void Single_guild_id_still_works()
    {
        Assert.Equal([123456789012345678UL], Load("123456789012345678").CommandGuildIds);
    }

    [Fact]
    public void Comma_separated_guild_ids_are_trimmed_deduplicated_and_keep_order()
    {
        var options = Load(" 111111111111111111, 222222222222222222 ,,111111111111111111,333333333333333333");

        Assert.Equal([111111111111111111UL, 222222222222222222UL, 333333333333333333UL], options.CommandGuildIds);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("111111111111111111,not-an-id")]
    [InlineData("111111111111111111;222222222222222222")]
    [InlineData("-5")]
    [InlineData("0")]
    public void Invalid_guild_id_stops_startup(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Load(value));
        Assert.Contains("DISCORD_COMMAND_GUILD_ID", ex.Message);
    }
}
