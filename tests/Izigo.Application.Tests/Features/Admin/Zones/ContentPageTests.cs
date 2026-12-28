using FluentAssertions;
using Izigo.Application.Features.Admin.Zones.Commands;
using Izigo.Application.Features.Admin.Zones.Queries;
using Izigo.Application.Features.Config.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Xunit;

namespace Izigo.Application.Tests.Features.Admin.Zones;

public class ContentPageTests
{
    [Fact]
    public async Task EditorGetsTheWholeText_InEveryLanguage()
    {
        using var db = DbContextFactory.Create();
        var text = new string('a', 900);
        db.AppPages.AddRange(
            new AppPage { Slug = "terms", Market = "ci", Language = "fr", Content = text },
            new AppPage { Slug = "terms", Market = "ci", Language = "ar", Content = "ar" });
        await db.SaveChangesAsync();

        var page = await new GetAdminContentPageHandler(db).Handle(new GetAdminContentPageQuery("terms", "ci"), default);

        page!.Texts["fr"].Should().Be(text);
        page.Texts.Keys.Should().BeEquivalentTo("fr", "ar");
    }

    [Fact]
    public async Task Unpublishing_HidesThePageFromTheApps_AndPublishingBringsItBack()
    {
        using var db = DbContextFactory.Create();
        db.AppPages.Add(new AppPage { Slug = "terms", Market = "ci", Language = "fr", Content = "Texte" });
        await db.SaveChangesAsync();
        var edit = new UpdateContentHandler(db, FakeServices.Audit());
        var app = new GetPageHandler(db);

        await edit.Handle(new UpdateContentCommand("terms", "ci", null, null, false, "stf_1", "Ada"), default);
        await app.Invoking(a => a.Handle(new GetPageQuery("terms", "fr", "ci"), default)).Should().ThrowAsync<KeyNotFoundException>();

        await edit.Handle(new UpdateContentCommand("terms", "ci", null, "Text", true, "stf_1", "Ada"), default);
        (await app.Handle(new GetPageQuery("terms", "en", "ci"), default)).Content.Should().Be("Text");
        (await app.Handle(new GetPageQuery("terms", "fr", "ci"), default)).Content.Should().Be("Texte");
    }
}
