using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Blog;
using Izigo.Application.Tests.Helpers;
using Izigo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Izigo.Application.Tests.Features.Admin;

public class BlogTests
{
    private readonly ApplicationDbContext _db = DbContextFactory.Create();
    private readonly Mock<IWebsite> _site = new();

    public BlogTests() => _site.Setup(s => s.RebuildAsync(It.IsAny<CancellationToken>())).ReturnsAsync("started");

    private static readonly BlogTexts En = new("Rain in Conakry", "What to do.", "## Before\n\nPay {car.min} GNF.");
    private static readonly BlogTexts Fr = new("La pluie à Conakry", "Que faire.", "## Avant\n\nPayez {car.min} GNF.");

    private Task<BlogResult> Save(string? id = null, BlogTexts? en = null, BlogTexts? fr = null, bool publish = false, string? slug = null,
        string category = "news", string? cover = null, DateTime? seen = null) =>
        new SaveBlogPostHandler(_db, FakeServices.Audit(), FakeServices.FileStorage(), _site.Object)
            .Handle(new(id, slug, category, cover, en ?? En, fr ?? Fr, publish, seen, "s", "S"), default);

    [Fact]
    public async Task The_first_articles_are_added_once_and_all_pass_our_own_check()
    {
        await DbSeeder.SeedBlogAsync(_db, NullLogger.Instance);
        await DbSeeder.SeedBlogAsync(_db, NullLogger.Instance);
        var posts = await _db.BlogPosts.ToListAsync();
        posts.Should().HaveCount(6).And.OnlyContain(p => p.IsPublished && p.TitleFr != "" && !p.BodyEn.StartsWith("---"));
        posts.Should().OnlyContain(p => BlogText.Problem(p.BodyEn) == null && BlogText.Problem(p.BodyFr) == null && BlogText.Categories.Contains(p.Category));
        ((object[])await new GetBlogHandler(_db, FakeServices.FileStorage()).Handle(new(), default)).Should().HaveCount(6);
    }

    [Fact]
    public async Task A_draft_stays_private_until_published_and_then_keeps_its_address()
    {
        (await Save(fr: new(null, null, null))).Success.Should().BeTrue();
        var post = await _db.BlogPosts.SingleAsync();
        post.Slug.Should().Be("rain-in-conakry");
        ((object[])await new GetBlogHandler(_db, FakeServices.FileStorage()).Handle(new(), default)).Should().BeEmpty();
        _site.Verify(s => s.RebuildAsync(It.IsAny<CancellationToken>()), Times.Never);

        (await Save(post.Id, fr: new("La pluie", "", "x"), publish: true)).ErrorCode.Should().Be("BOTH_LANGUAGES_REQUIRED");
        (await Save(post.Id, slug: "rain", publish: true)).Success.Should().BeTrue();
        _site.Verify(s => s.RebuildAsync(It.IsAny<CancellationToken>()), Times.Once);
        (await Save(post.Id, slug: "other", publish: true)).ErrorCode.Should().Be("ADDRESS_FIXED");
        (await Save(slug: "rain")).ErrorCode.Should().Be("ADDRESS_TAKEN");
    }

    [Fact]
    public async Task The_last_story_stays_and_only_drafts_are_deleted()
    {
        await Save(publish: true);
        var post = await _db.BlogPosts.SingleAsync();
        (await Save(post.Id)).ErrorCode.Should().Be("LAST_POST");
        await Save(slug: "second", publish: true);
        var date = post.PublishedAt;
        (await Save(post.Id)).Success.Should().BeTrue();
        await Save(post.Id, publish: true);
        post.PublishedAt.Should().Be(date);

        var delete = new DeleteBlogPostHandler(_db, FakeServices.Audit());
        (await delete.Handle(new(post.Id, "s", "S"), default)).ErrorCode.Should().Be("ONLY_DRAFTS");
        await Save(slug: "third");
        (await delete.Handle(new(_db.BlogPosts.Single(p => p.Slug == "third").Id, "s", "S"), default)).Success.Should().BeTrue();
        _db.BlogPosts.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_colleagues_change_is_not_overwritten()
    {
        await Save();
        var post = await _db.BlogPosts.SingleAsync();
        var seen = post.UpdatedAt;
        (await Save(post.Id, seen: seen)).Success.Should().BeTrue();
        post.UpdatedAt = seen.AddMinutes(1);
        (await Save(post.Id, seen: seen)).ErrorCode.Should().Be("CHANGED_BY_SOMEONE");
    }

    [Theory]
    [InlineData("Costs {car.price}", "UNKNOWN_VALUE")]
    [InlineData("{price}", "UNKNOWN_VALUE")]
    [InlineData("![Home](homepage)", "UNKNOWN_PICTURE")]
    [InlineData("[here](javascript:alert(1))", "BAD_LINK")]
    [InlineData("[here](//evil.example)", "BAD_LINK")]
    [InlineData("[here](http://zenride.example)", "BAD_LINK")]
    [InlineData("[a](/blog/x/) [b](https://zenride.example/a) [c](mailto:a@b.c) [[to fill in]] {share}% ![x](home,choose)", null)]
    [InlineData("![x](home,choose)", null)]
    public void Only_what_the_website_can_show_is_accepted(string text, string? code) => BlogText.Problem(text)?.Code.Should().Be(code);

    [Theory]
    [InlineData("", "news", null, "TITLE_REQUIRED")]
    [InlineData("A", "sport", null, "UNKNOWN_CATEGORY")]
    [InlineData("A", "news", "kyc/passport.jpg", "BAD_COVER")]
    [InlineData("A", "news", "blog/../kyc/a.jpg", "BAD_COVER")]
    [InlineData("!!!", "news", null, "BAD_ADDRESS")]
    public async Task Bad_input_is_refused(string title, string category, string? cover, string code) =>
        (await Save(en: new(title, "", ""), fr: new("", "", ""), category: category, cover: cover)).ErrorCode.Should().Be(code);

    [Fact]
    public async Task A_cover_must_really_be_a_picture()
    {
        var upload = new UploadBlogCoverHandler(FakeServices.FileStorage());
        (await upload.Handle(new("<svg onload=alert(1)>"u8.ToArray()), default)).ErrorCode.Should().Be("NOT_A_PICTURE");
        (await upload.Handle(new([]), default)).ErrorCode.Should().Be("NOT_A_PICTURE");
        (await upload.Handle(new([0xFF, 0xD8, 0xFF, 0xE0, 1, 2]), default)).Success.Should().BeTrue();
    }
}
