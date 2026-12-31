using System;
using System.Linq;
using System.Threading.Tasks;
using Discord;
using Discord.Interactions;
using Quartermaster.Core.Data;
using Quartermaster.Core.Models;

namespace Quartermaster.Bot.Modules;

public class ModerationModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly IDatabaseService _db;

    public ModerationModule(IDatabaseService db)
    {
        _db = db;
    }

    [SlashCommand("warn", "Issue a warning to a member")]
    [RequireUserPermission(GuildPermission.ManageMessages)]
    public async Task WarnAsync(IGuildUser user, string? reason = null)
    {
        if (user.IsBot)
        {
            await RespondAsync("You cannot warn a bot!", ephemeral: true);
            return;
        }

        var guildId = Context.Guild.Id.ToString();
        var messageReason = reason ?? "No reason provided";
        await _db.AddWarningAsync(new Warning
        {
            UserId = user.Id.ToString(),
            GuildId = guildId,
            ModeratorId = Context.User.Id.ToString(),
            Reason = messageReason,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        var warnings = (await _db.GetWarningsAsync(guildId, user.Id.ToString())).ToList();
        await _db.AddAuditLogAsync(guildId, "MOD_WARN", user.Id.ToString(), $"Reason: {messageReason}");

        var embed = new EmbedBuilder()
            .WithColor(Color.Gold)
            .WithTitle("⚠️ User Warned")
            .WithDescription($"{user.Mention} has been warned.")
            .AddField("Moderator", Context.User.Mention, true)
            .AddField("Total Warnings", warnings.Count.ToString(), true)
            .AddField("Reason", messageReason, false)
            .WithCurrentTimestamp()
            .Build();

        await RespondAsync(embed: embed, ephemeral: true);

        try
        {
            await user.SendMessageAsync($"⚠️ You have been warned in **{Context.Guild.Name}** for: {messageReason}\nTotal warnings: {warnings.Count}");
        }
        catch
        {
        }
    }

    [SlashCommand("prune", "Delete a specified number of recent messages")]
    [RequireUserPermission(GuildPermission.ManageMessages)]
    [RequireBotPermission(ChannelPermission.ManageMessages)]
    public async Task PruneAsync(int amount)
    {
        if (amount <= 0 || amount > 100)
        {
            await RespondAsync("Please specify an amount between 1 and 100.", ephemeral: true);
            return;
        }

        if (Context.Channel is not ITextChannel textChannel)
        {
            await RespondAsync("This command can only be used in text channels.", ephemeral: true);
            return;
        }

        var messages = await Context.Channel.GetMessagesAsync(amount).FlattenAsync();
        var filtered = messages
            .Where(x => (DateTimeOffset.UtcNow - x.Timestamp).TotalDays < 14)
            .ToList();

        if (filtered.Count == 0)
        {
            await RespondAsync("No messages younger than 14 days found to delete.", ephemeral: true);
            return;
        }

        await textChannel.DeleteMessagesAsync(filtered);
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "MOD_PRUNE", Context.User.Id.ToString(), $"Deleted {filtered.Count} message(s) in #{textChannel.Name}");
        await RespondAsync($"🧹 Cleared **{filtered.Count}** message(s).", ephemeral: true);
    }

    [SlashCommand("kick", "Remove a member from the server")]
    [RequireUserPermission(GuildPermission.KickMembers)]
    [RequireBotPermission(GuildPermission.KickMembers)]
    public async Task KickAsync(IGuildUser user, string? reason = null)
    {
        await user.KickAsync(reason);
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "MOD_KICK", user.Id.ToString(), reason ?? "No reason provided");
        await RespondAsync($"👢 {user.Username} has been kicked from the server.", ephemeral: true);
    }

    [SlashCommand("ban", "Ban a member from the server")]
    [RequireUserPermission(GuildPermission.BanMembers)]
    [RequireBotPermission(GuildPermission.BanMembers)]
    public async Task BanAsync(IGuildUser user, string? reason = null)
    {
        var messageReason = reason ?? "No reason provided";
        try { await user.SendMessageAsync($"You have been banned from **{Context.Guild.Name}**. Reason: {messageReason}"); } catch { }
        await user.Guild.AddBanAsync(user, 0, messageReason);
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "MOD_BAN", user.Id.ToString(), messageReason);
        await RespondAsync($"🔨 {user.Username} has been banned. Reason: {messageReason}", ephemeral: true);
    }

    [SlashCommand("mute", "Add the configured mute role to a member")]
    [RequireUserPermission(GuildPermission.ModerateMembers)]
    [RequireBotPermission(GuildPermission.ManageRoles)]
    public async Task MuteAsync(IGuildUser user, string? reason = null)
    {
        var settings = await _db.GetGuildSettingsOrDefaultAsync(Context.Guild.Id.ToString());
        var rawRole = settings.MuteRole?.Trim().Trim('\'');
        if (string.IsNullOrWhiteSpace(rawRole) || !ulong.TryParse(rawRole, out var muteRoleId))
        {
            await RespondAsync("Mute role is not configured for this server. Set it up in the dashboard.", ephemeral: true);
            return;
        }

        var muteRole = Context.Guild.GetRole(muteRoleId);
        if (muteRole == null)
        {
            await RespondAsync("Configured mute role could not be found.", ephemeral: true);
            return;
        }

        await user.AddRoleAsync(muteRole);
        var messageReason = reason ?? "No reason provided";
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "MOD_MUTE", user.Id.ToString(), messageReason);
        await RespondAsync($"🔇 {user.Mention} has been muted with {muteRole.Mention}. Reason: {messageReason}", ephemeral: true);
    }

    [SlashCommand("unmute", "Remove the configured mute role from a member")]
    [RequireUserPermission(GuildPermission.ModerateMembers)]
    [RequireBotPermission(GuildPermission.ManageRoles)]
    public async Task UnmuteAsync(IGuildUser user)
    {
        var settings = await _db.GetGuildSettingsOrDefaultAsync(Context.Guild.Id.ToString());
        var rawRole = settings.MuteRole?.Trim().Trim('\'');
        if (string.IsNullOrWhiteSpace(rawRole) || !ulong.TryParse(rawRole, out var muteRoleId))
        {
            await RespondAsync("Mute role is not configured for this server.", ephemeral: true);
            return;
        }

        var muteRole = Context.Guild.GetRole(muteRoleId);
        if (muteRole == null)
        {
            await RespondAsync("Configured mute role could not be found.", ephemeral: true);
            return;
        }

        await user.RemoveRoleAsync(muteRole);
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "MOD_UNMUTE", user.Id.ToString(), "Mute role removed");
        await RespondAsync($"🔊 {user.Mention} has been unmuted.", ephemeral: true);
    }

    [SlashCommand("tempban", "Temporarily ban a member")]
    [RequireUserPermission(GuildPermission.BanMembers)]
    [RequireBotPermission(GuildPermission.BanMembers)]
    public async Task TempbanAsync(IGuildUser user, int durationHours, string? reason = null)
    {
        if (durationHours <= 0)
        {
            await RespondAsync("Duration must be at least 1 hour.", ephemeral: true);
            return;
        }

        var messageReason = reason ?? "No reason provided";
        var expiresAt = DateTimeOffset.UtcNow.AddHours(durationHours);

        await user.Guild.AddBanAsync(user, 0, $"{messageReason} | Tempban for {durationHours} hour(s)");
        await _db.AddTempBanAsync(Context.Guild.Id.ToString(), user.Id.ToString(), expiresAt.ToUnixTimeSeconds());
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "MOD_TEMPBAN", user.Id.ToString(), $"{messageReason} | Expires {expiresAt:O}");
        await RespondAsync($"⏳ {user.Username} has been banned for {durationHours} hour(s).", ephemeral: true);
    }

    [SlashCommand("warnings", "Show warnings for a member")]
    [RequireUserPermission(GuildPermission.ManageMessages)]
    public async Task WarningsAsync(IGuildUser user)
    {
        var warnings = (await _db.GetWarningsAsync(Context.Guild.Id.ToString(), user.Id.ToString())).ToList();
        if (warnings.Count == 0)
        {
            await RespondAsync($"{user.Mention} has no warnings.", ephemeral: true);
            return;
        }

        var description = string.Join("\n\n", warnings.Select((warning, index) =>
            $"**{index + 1}.** {warning.Reason ?? "No reason provided"}\n*By <@{warning.ModeratorId}> on <t:{warning.Timestamp}:f>*"));

        var embed = new EmbedBuilder()
            .WithColor(Color.Orange)
            .WithTitle($"Warnings for {user.Username}")
            .WithDescription(description)
            .WithFooter($"Total warnings: {warnings.Count}")
            .WithCurrentTimestamp()
            .Build();

        await RespondAsync(embed: embed, ephemeral: true);
    }

    [SlashCommand("clearwarnings", "Clear all warnings for a member")]
    [RequireUserPermission(GuildPermission.Administrator)]
    public async Task ClearWarningsAsync(IGuildUser user)
    {
        await _db.ClearWarningsAsync(Context.Guild.Id.ToString(), user.Id.ToString());
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "MOD_CLEARWARNINGS", user.Id.ToString(), "All warnings cleared");
        await RespondAsync($"✅ Cleared all warnings for {user.Mention}.", ephemeral: true);
    }

    [SlashCommand("add-gold", "Give gold to a user (Admin only)")]
    [RequireUserPermission(GuildPermission.Administrator)]
    public async Task AddGoldAsync(IGuildUser user, int amount)
    {
        var userData = await _db.GetUserAsync(user.Id.ToString(), Context.Guild.Id.ToString())
                       ?? new User { UserId = user.Id.ToString(), GuildId = Context.Guild.Id.ToString() };

        userData.Gold += amount;
        await _db.UpdateUserAsync(userData);
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "ADMIN_ADD_GOLD", user.Id.ToString(), $"Amount: {amount}");
        await RespondAsync($"💰 Adjusted {user.Mention}'s gold by **{amount:N0}**. New balance: **{userData.Gold:N0}**.", ephemeral: true);
    }

    [SlashCommand("set-level", "Set a user's level (Admin only)")]
    [RequireUserPermission(GuildPermission.Administrator)]
    public async Task SetLevelAsync(IGuildUser user, int level)
    {
        if (level < 0)
        {
            await RespondAsync("Level must be 0 or higher.", ephemeral: true);
            return;
        }

        var userData = await _db.GetUserAsync(user.Id.ToString(), Context.Guild.Id.ToString())
                       ?? new User { UserId = user.Id.ToString(), GuildId = Context.Guild.Id.ToString() };

        userData.Level = level;
        userData.Xp = 0;
        await _db.UpdateUserAsync(userData);
        await _db.AddAuditLogAsync(Context.Guild.Id.ToString(), "ADMIN_SET_LEVEL", user.Id.ToString(), $"Level: {level}");
        await RespondAsync($"📈 Set {user.Mention}'s level to **{level}**.", ephemeral: true);
    }
}
