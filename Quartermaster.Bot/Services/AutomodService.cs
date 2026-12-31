using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Quartermaster.Core.Data;

namespace Quartermaster.Bot.Services;

public class AutomodService
{
    private readonly IDatabaseService _db;
    private readonly ConcurrentDictionary<string, List<long>> _messageTracker = new();
    private static readonly Regex LinkRegex = new(@"(https?://[^\s]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InviteRegex = new(@"(discord\.gg|discordapp\.com/invite|discord\.com/invite)/[a-zA-Z0-9]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EmojiRegex = new(@"<a?:\w+:\d+>|[\u2600-\u27BF]|[\uD83C-\uDBFF][\uDC00-\uDFFF]", RegexOptions.Compiled);

    public AutomodService(IDatabaseService db)
    {
        _db = db;
    }

    public async Task<bool> IsMessageBlockedAsync(SocketUserMessage message)
    {
        if (message.Author.IsBot || message.Channel is not SocketTextChannel textChannel) return false;

        // Exempt server moderators & administrators so official release/support links are never deleted.
        if (message.Author is SocketGuildUser guildUser &&
            (guildUser.GuildPermissions.Administrator || guildUser.GuildPermissions.ManageMessages))
        {
            return false;
        }

        var guildId = textChannel.Guild.Id.ToString();
        var settings = await _db.GetAutomodSettingsOrDefaultAsync(guildId);
        var content = message.Content ?? string.Empty;

        // 1. Bad Words Check (whole-word boundary match to avoid false positives like "class"/"pass")
        if (settings.BadwordsEnabled == 1)
        {
            var blacklist = await _db.GetBlacklistWordsAsync(guildId);
            if (blacklist.Any(word =>
                !string.IsNullOrWhiteSpace(word) &&
                Regex.IsMatch(content, $@"\b{Regex.Escape(word.Trim())}\b", RegexOptions.IgnoreCase)))
            {
                await TryDeleteAndWarnAsync(message, textChannel, guildId, "AUTOMOD_BADWORD", $"⚠️ {message.Author.Mention}, that word is not allowed here!");
                return true;
            }
        }

        // 2. Link Detection
        if (settings.LinksEnabled == 1 && LinkRegex.IsMatch(content))
        {
            await TryDeleteAndWarnAsync(message, textChannel, guildId, "AUTOMOD_LINK", $"⚠️ {message.Author.Mention}, links are not allowed!");
            return true;
        }

        // 3. Invite Detection
        if (settings.InvitesEnabled == 1 && InviteRegex.IsMatch(content))
        {
            await TryDeleteAndWarnAsync(message, textChannel, guildId, "AUTOMOD_INVITE", $"⚠️ {message.Author.Mention}, Discord invites are not allowed!");
            return true;
        }

        // 4. Emoji Spam
        if (settings.EmojiSpamEnabled == 1)
        {
            var emojiCount = EmojiRegex.Matches(content).Count;
            if (emojiCount > settings.EmojiThreshold)
            {
                await TryDeleteAndWarnAsync(message, textChannel, guildId, "AUTOMOD_EMOJI", $"⚠️ {message.Author.Mention}, too many emojis!");
                return true;
            }
        }

        // 5. Caps Spam
        if (settings.CapsSpamEnabled == 1 && content.Length > 10)
        {
            var letters = content.Count(char.IsLetter);
            if (letters > 6)
            {
                var capsCount = content.Count(char.IsUpper);
                var percentage = (double)capsCount / letters * 100;
                if (percentage > settings.CapsThreshold)
                {
                    await TryDeleteAndWarnAsync(message, textChannel, guildId, "AUTOMOD_CAPS", $"⚠️ {message.Author.Mention}, please stop shouting!");
                    return true;
                }
            }
        }

        // 6. Mention Spam
        if (settings.MentionSpamEnabled == 1)
        {
            var mentionCount = message.MentionedUsers.Count + message.MentionedRoles.Count;
            if (mentionCount > settings.MentionThreshold)
            {
                await TryDeleteAndWarnAsync(message, textChannel, guildId, "AUTOMOD_MENTIONS", $"⚠️ {message.Author.Mention}, please don't spam mentions!");
                return true;
            }
        }

        // 7. General Spam Burst (per-guild key + real 2-minute Discord timeout when permitted)
        if (settings.SpamEnabled == 1)
        {
            var key = $"{guildId}:{message.Author.Id}";
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const long window = 5000;
            bool tripped;

            var userMessages = _messageTracker.GetOrAdd(key, _ => new List<long>());
            lock (userMessages)
            {
                userMessages.Add(now);
                userMessages.RemoveAll(t => now - t > window);
                tripped = userMessages.Count >= Math.Max(2, settings.SpamThreshold);
                if (tripped) userMessages.Clear();
            }

            if (tripped)
            {
                bool timedOut = false;
                if (message.Author is SocketGuildUser spammer)
                {
                    try
                    {
                        await spammer.SetTimeOutAsync(TimeSpan.FromMinutes(2), new RequestOptions { AuditLogReason = "Quartermaster AutoMod spam burst" });
                        timedOut = true;
                    }
                    catch
                    {
                    }
                }

                var notice = timedOut
                    ? $"🚫 {message.Author.Mention} was timed out for 2 minutes for spamming."
                    : $"⚠️ {message.Author.Mention}, please slow down (spam filter triggered).";
                await TryDeleteAndWarnAsync(message, textChannel, guildId, "AUTOMOD_SPAM", notice);
                return true;
            }
        }

        return false;
    }

    private async Task TryDeleteAndWarnAsync(SocketUserMessage message, SocketTextChannel channel, string guildId, string action, string notice)
    {
        try { await message.DeleteAsync(); } catch { }
        try { await _db.AddAuditLogAsync(guildId, action, message.Author.Id.ToString(), $"Channel: #{channel.Name}"); } catch { }
        try { await channel.SendMessageAsync(notice); } catch { }
    }
}
