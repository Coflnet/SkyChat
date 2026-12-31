using System.Threading.Tasks;
using Coflnet.Sky.Chat.Models;
using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using Newtonsoft.Json;
using RestSharp;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.PlayerName.Client.Api;
using System.Diagnostics;
using System.Globalization;

namespace Coflnet.Sky.Chat.Services;

/// <summary>
/// Core service handling validation and distribution of messages
/// </summary>
public class ChatService
{
    private ChatDbContext db;
    private ConnectionMultiplexer connection;
    private ChatBackgroundService backgroundService;
    private IPlayerNameApi playerNameApi;
    private ActivitySource activitySource;
    private static ConcurrentQueue<DbMessage> recentMessages = new ConcurrentQueue<DbMessage>();
    ConcurrentDictionary<string, int> filterSkipAttempts = new();
    static HashSet<string> BadWords = new() { " cock ", "penis ", " ass ", "b.com", "@everyone", "@here", " retard", " qf ", " kys ", "k y s",
        "nigger", "niggger", "niger", "nigga", "n1gger", " fag ", "faggot", "fuck you",
        "my ah", "/ah ", " im selling", "i am selling", "selling cofl coins ",
        "love femboy",
        "д","б", "л", "й", "п", "ь", "ж"
     };
    static Prometheus.Counter messagesSent = Prometheus.Metrics.CreateCounter("sky_chat_messages_sent", "Count of messages distributed");
    /// <summary>
    /// Sentinel <see cref="Mute.Muter"/> value used for mutes issued by the automated
    /// repeat-offender chat filter (see <see cref="AssertMessageSendable"/>), as opposed to
    /// mutes issued by a human moderator (which carry the moderator's Minecraft uuid).
    /// </summary>
    internal const string AutomatedFilterMuterId = "chat-service";
    internal const int MaxHistoryMessages = 20_000;
    private ILogger<ChatService> Logger;
    private EmojiService emojiService;
    private MuteService muteService;

    /// <summary>
    /// Creates a new instance of <see cref="ChatService"/>
    /// </summary>
    /// <param name="db"></param>
    /// <param name="connection"></param>
    /// <param name="backgroundService"></param>
    /// <param name="logger"></param>
    /// <param name="emojiService"></param>
    /// <param name="muteService"></param>
    /// <param name="playerNameApi"></param>
    /// <param name="activitySource"></param>
    public ChatService(ChatDbContext db,
        ConnectionMultiplexer connection,
        ChatBackgroundService backgroundService,
        ILogger<ChatService> logger,
        EmojiService emojiService,
        MuteService muteService,
        IPlayerNameApi playerNameApi,
        ActivitySource activitySource)
    {
        this.db = db;
        this.connection = connection;
        this.backgroundService = backgroundService;
        Logger = logger;
        this.emojiService = emojiService;
        this.muteService = muteService;
        this.playerNameApi = playerNameApi;
        this.activitySource = activitySource;
    }

    /// <summary>
    /// Send a new message
    /// </summary>
    /// <param name="message"></param>
    /// <param name="clientToken"></param>
    /// <returns></returns>
    public async Task<bool> SendMessage(ChatMessage message, string clientToken)
    {
        using var messageProcess = activitySource.StartActivity("SendMessage");
        var client = backgroundService.GetClient(clientToken);
        if (String.IsNullOrEmpty(message.Uuid))
            throw new ApiException("invalid_uuid", "The uuid of the sending player has to be set");
        if (message.ClientName == null)
            message.ClientName = client.Name;
        if (message.ClientName != client.Name)
            throw new ApiException("token_mismatch", "Client name does not match with the provided token");

        ThrowIfSpam(message);
        var dbMessage = new DbMessage()
        {
            ClientId = client.Id,
            Content = message.Message,
            Sender = message.Uuid,
            Timestamp = DateTime.UtcNow
        };
        recentMessages.Enqueue(dbMessage);
        if (recentMessages.Count >= 10)
            recentMessages.TryDequeue(out _);
        try
        {
            await AssertMessageSendable(message, clientToken);
        }
        catch (ApiException)
        {
            db.Messages.Add(dbMessage);
            await db.SaveChangesAsync();
            throw;
        }

        await FillName(message);

        var pubsub = connection.GetSubscriber();
        var original = message.Message;
        message.Message = emojiService.ReplaceIn(message.Message);
        var replaced = JsonConvert.SerializeObject(message);
        message.Message = original;
        var response = await pubsub.PublishAsync("chat", replaced).ConfigureAwait(false);
        Console.WriteLine($"Sent message to {response} clients");
        db.Messages.Add(dbMessage);
        await db.SaveChangesAsync();
        _ = Task.Run(async () => await backgroundService.SendWebhooks(message).ConfigureAwait(false));
        messagesSent.Inc();
        return true;
    }

    private async Task FillName(ChatMessage message)
    {
        using var activity = activitySource.StartActivity("FillName");
        var tries = 0;
        while (string.IsNullOrEmpty(message.Name))
        {
            var result = await playerNameApi.PlayerNameNameUuidGetAsync(message.Uuid).ConfigureAwait(false);
            message.Name = result;
            if (tries++ > 3)
            {
                message.Name = "invalid name";
                break;
            }
        }
    }

    private static void ThrowIfSpam(ChatMessage message)
    {
        var wasLastMessage = recentMessages.OrderByDescending(m => m.Timestamp).Take(1).Where(f => f.Sender == message.Uuid && f.Content == message.Message).Any();
        var alreadySentLong = recentMessages.Where(f => f.Sender == message.Uuid && f.Content == message.Message && message.Message.Length > 6).Any();
        if (wasLastMessage || alreadySentLong)
            throw new ApiException("message_spam", "Please don't send the same message twice");
    }

    private async Task AssertMessageSendable(ChatMessage message, string clientToken)
    {
        using var activity = activitySource.StartActivity("AssertMessageSendable");
        Mute mute = await muteService.GetMute(message.Uuid);
        if (mute != default)
            throw new ApiException("user_muted", GetMuteMessage(mute));
        var normalizedMsg = ' ' + message.Message.ToLower().Replace("_", "").Replace("-", "").Replace(".","") + ' ';
        if (normalizedMsg.Contains("my ah "))
            throw new ApiException("rule_2", "You shouldn't talk about your ah in the chat, that's considered advertising and not allowed");
        if (BadWords.Any(word => normalizedMsg.Contains(word)))
        {
            filterSkipAttempts.AddOrUpdate(message.Uuid, 1, (key, value) => value + 1);
            if (filterSkipAttempts[message.Uuid] >= 3)
            {
                await muteService.MuteUser(new Mute()
                {
                    Expires = DateTime.UtcNow.AddMinutes(15),
                    Message = "You violated the chat rules",
                    Uuid = message.Uuid,
                    Timestamp = DateTime.UtcNow,
                    Muter = AutomatedFilterMuterId,
                }, clientToken);
                filterSkipAttempts[message.Uuid] = 0;
                filterSkipAttempts.Clear();
            }
            throw new ApiException("bad_words", "message contains bad words and was denied");
        }
        var lowerMsg = message.Message.ToLower();
        if (lowerMsg.Contains(".com") && !lowerMsg.Contains("coflnet")
            || lowerMsg.Contains(".net")
            || lowerMsg.Contains(".gg")
            || lowerMsg.Contains(".de")
            || lowerMsg.Contains(".io"))
            throw new ApiException("link_found", "Please don't post links in global chat");
        if(message.Message.Contains("https://sky.coflnet.com/authmod"))
            throw new ApiException("auth_found", "Sharing your authorization link is not a good idea");

        if (normalizedMsg.Contains("binmaster"))
            throw new ApiException("illegal_script", "Binmaster violates the hypixel terms of service. Violating the TOS can get your account banned and wiped.");
    }

    /// <summary>
    /// Builds the DSA Art. 17 compliant "statement of reasons" shown to a muted user.
    /// Covers: (1) nature/scope/duration of the restriction, (2) the specific rule violated
    /// plus, if not yet redacted by <see cref="ChatBackgroundService"/>, the message that
    /// triggered it, (3) whether the decision was automated or taken by a human moderator
    /// (derived from <see cref="Mute.Muter"/>, see <see cref="AutomatedFilterMuterId"/>),
    /// and (4) how to request human review.
    /// </summary>
    internal static string GetMuteMessage(Mute mute)
    {
        var remaining = (DateTime.UtcNow - mute.Expires).ToString("d'd 'h'h 'm'm 's's'");
        var (ruleNumber, ruleTitle) = DescribeRule(mute.Rule);
        var ground = ruleNumber != null
            ? $"rule {ruleNumber} (\"{ruleTitle}\")"
            : "our chat rules";
        // Message is redacted to null by ChatBackgroundService's 96h retention sweep,
        // so quote it only while it is still available.
        var quote = string.IsNullOrWhiteSpace(mute.Message)
            ? string.Empty
            : $" Message that triggered this: \"{mute.Message}\"";
        var automationNotice = mute.Muter == AutomatedFilterMuterId
            ? "This decision was taken automatically by our chat filter."
            : "The mute was issued by a human moderator.";
        return $"You are muted until {mute.Expires.ToString("F")} ({remaining}); this only restricts sending messages in the public chat. "
            + $"Reason: you violated {ground}.{quote} "
            + $"{automationNotice} "
            + "You can ask for human review of this decision: support@coflnet.com. Your right to go to court is unaffected.";
    }

    private static (string Number, string Title) DescribeRule(MuteRule rule) => rule switch
    {
        MuteRule.BE_NICE => ("1", "Be nice"),
        MuteRule.NO_UNSOLICITED_ADVERTISING => ("2", "Do not advertise something nobody asked for"),
        _ => (null, null)
    };

    /// <summary>
    /// Messages of the last 24 hours, oldest first, at most <see cref="MaxHistoryMessages"/>
    /// </summary>
    public async Task<List<DbMessage>> GetLastDay()
    {
        return await SentAfter(db.Messages.AsNoTracking(), DateTime.UtcNow.AddDays(-1)).ToListAsync();
    }

    /// <summary>
    /// The timestamp has no index, so this only looks at the newest messages by id instead of scanning the whole table
    /// </summary>
    internal static IQueryable<DbMessage> SentAfter(IQueryable<DbMessage> messages, DateTime start)
    {
        return messages.OrderByDescending(m => m.Id).Take(MaxHistoryMessages)
            .Where(m => m.Timestamp >= start)
            .OrderBy(m => m.Timestamp).ThenBy(m => m.Id);
    }

    /// <summary>
    /// Deletes stored public-chat messages for one canonical Minecraft UUID.
    /// Moderation sanctions remain separate records and are not removed here.
    /// </summary>
    public async Task<(int MessagesDeleted, int ReportsDeleted)> DeleteUserMessages(string uuid)
    {
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var reportsDeleted = await db.Reports
                .Where(report => report.Message != null && report.Message.Sender == uuid)
                .ExecuteDeleteAsync();
            var messagesDeleted = await db.Messages
                .Where(message => message.Sender == uuid)
                .ExecuteDeleteAsync();
            await transaction.CommitAsync();
            return (messagesDeleted, reportsDeleted);
        });
    }

    /// <summary>
    /// Creates a new client, generates a new secure api key before saving it into the db
    /// </summary>
    /// <param name="client"></param>
    /// <returns></returns>
    public async Task<ModelClient> CreateClient(ModelClient client)
    {
        if (await db.Clients.Where(c => c.Name == client.Name).AnyAsync())
            throw new ApiException("client_exists", "A client with the same name already exists");
        var key = System.Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        Console.WriteLine("new key stars with " + key.Substring(0, 4));
        client.ApiKey = key;
        db.Add(client);
        await db.SaveChangesAsync();
        return client;
    }
}
