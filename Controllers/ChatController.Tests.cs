using System.Collections.Generic;
using System.Threading.Tasks;
using Coflnet.Sky.Chat.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace Coflnet.Sky.Chat;

public class ChatControllerTests
{
    [Test]
    public void DeletionTokenFailsClosed()
    {
        var valid = new string('a', 32);

        Assert.Multiple(() =>
        {
            Assert.That(ChatController.HasValidDeletionToken(null, valid), Is.False);
            Assert.That(ChatController.HasValidDeletionToken("", valid), Is.False);
            Assert.That(ChatController.HasValidDeletionToken("short", "short"), Is.False);
            Assert.That(ChatController.HasValidDeletionToken(valid, new string('b', 32)), Is.False);
            Assert.That(ChatController.HasValidDeletionToken(valid, valid), Is.True);
        });
    }

    [TestCase(null)]
    [TestCase("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    public async Task HistoryIsHiddenWithoutAdminToken(string supplied)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { { "CLIENT_ADMIN_TOKEN", new string('a', 32) } })
            .Build();
        var controller = new ChatController(null, null, null, configuration);

        var response = await controller.GetMessages(supplied);

        Assert.That(response.Result, Is.InstanceOf<NotFoundResult>());
    }
}
