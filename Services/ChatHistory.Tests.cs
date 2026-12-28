using System;
using System.Linq;
using Coflnet.Sky.Chat.Models;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Coflnet.Sky.Chat.Services;

public class ChatHistoryTests
{
    private static readonly DateTime Start = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void ReturnsOnlyMessagesSinceStartOldestFirst()
    {
        var messages = new[] { Message(4, 5), Message(1, -1), Message(3, 0), Message(2, 1) }.AsQueryable();

        var ids = ChatService.SentAfter(messages, Start).Select(m => m.Id);

        Assert.That(ids, Is.EqualTo(new[] { 3, 2, 4 }));
    }

    [Test]
    public void LimitsReadRowsBeforeComparingTheUnindexedTimestamp()
    {
        var options = new DbContextOptionsBuilder<ChatDbContext>()
            .UseMySql("server=unused", new MariaDbServerVersion(new Version(10, 5, 5))).Options;
        using var db = new ChatDbContext(options);

        var sql = ChatService.SentAfter(db.Messages, Start).ToQueryString();

        Assert.That(sql, Does.Match(@"(?s)ORDER BY `\w+`\.`Id` DESC\s+LIMIT .*\) AS .*WHERE .*`Timestamp` >="));
    }

    private static DbMessage Message(int id, int minutes) => new() { Id = id, Timestamp = Start.AddMinutes(minutes) };
}
