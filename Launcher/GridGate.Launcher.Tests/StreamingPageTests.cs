using System.Net;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using GridGate.Launcher.Core;
using GridGate.Launcher.Core.Settings;
using GridGate.Launcher.Pages;
using Xunit;

namespace GridGate.Launcher.Tests;

/// <summary>The public Music streams page: open to visitors, in the menu, with the six stream hosts' links opening apart.</summary>
public sealed class StreamingPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LauncherFactory Factory() =>
        new(s => s with
        {
            GridName = "Avalon",
            SetupToken = null,
            Setup = s.Setup with { OwnerCreated = true, Finished = true, Owner = new OwnerInfo("Test", "Owner", TestAuth.OwnerId) },
            Languages = new LanguageSettings { Offered = Languages.BuiltIn },
        })
        {
            Before = TestAuth.Apply,
        };

    private static async Task<IHtmlDocument> PageAsync(LauncherFactory f, string? lang = null)
    {
        using var client = f.CreateClient(new() { AllowAutoRedirect = false });
        using var req = new HttpRequestMessage(HttpMethod.Get, "/streaming");
        if (lang is not null) req.Headers.Add("Cookie", "gg-lang=" + lang);
        using var r = await client.SendAsync(req, Ct);
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"/streaming answered {(int)r.StatusCode}");
        return new HtmlParser().ParseDocument(await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Visitor_sees_the_guide_and_six_hosts()
    {
        await using var f = Factory();
        var page = await PageAsync(f);

        Assert.Equal("Music and streams", page.QuerySelector("main h1")!.TextContent.Trim());
        Assert.Equal("Music and streams - Avalon", page.Title);
        Assert.NotNull(page.QuerySelector("#streaming-how"));
        Assert.NotNull(page.QuerySelector("#streaming-listen"));
        Assert.Equal(5, page.QuerySelectorAll("#streaming-dj li").Length);

        var links = page.QuerySelectorAll("#streaming-hosts a.streaming-visit");
        Assert.Equal(StreamingModel.Hosts.Select(h => h.Url), links.Select(a => a.GetAttribute("href")));
        Assert.Equal(6, links.Length);
        Assert.All(links, a =>
        {
            Assert.StartsWith("https://", a.GetAttribute("href"));
            Assert.Equal("_blank", a.GetAttribute("target"));
            Assert.Contains("noopener", a.GetAttribute("rel"));
            Assert.Contains("noreferrer", a.GetAttribute("rel"));
        });
        Assert.Equal(StreamingModel.Hosts.Select(h => h.Name),
            page.QuerySelectorAll("#streaming-hosts .front-card-name").Select(n => n.TextContent.Trim()));
        Assert.StartsWith("Avalon has no ties", page.QuerySelector("#streaming-note")!.TextContent.Trim());
    }

    [Fact]
    public async Task Menu_links_the_page()
    {
        await using var f = Factory();
        var page = await PageAsync(f);

        var link = page.QuerySelector("header details#site-menu a#menu-streaming")!;
        Assert.Equal("/streaming", link.GetAttribute("href"));
        Assert.Equal("/img/icons.svg#music", link.QuerySelector("svg use")!.GetAttribute("href"));
        Assert.Equal("Music streams", link.TextContent.Trim());
    }

    [Fact]
    public async Task Page_follows_the_visitors_language()
    {
        await using var f = Factory();
        var page = await PageAsync(f, "de");

        Assert.Equal("Musik und Streams", page.QuerySelector("main h1")!.TextContent.Trim());
        Assert.StartsWith("Avalon hat keine Verbindung", page.QuerySelector("#streaming-note")!.TextContent.Trim());
    }
}
