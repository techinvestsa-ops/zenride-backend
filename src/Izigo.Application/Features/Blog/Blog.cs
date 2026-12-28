using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Models;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Blog;

public record BlogTexts(string? Title, string? Intro, string? Body);

public record BlogResult(bool Success, string? ErrorCode, object? Data = null, string? What = null);

// ── GET /blog ─────────────────────────────────────────────────────────────────
// Everything the website needs to build its blog. Published posts only.

public record GetBlogQuery : IRequest<object>;

public class GetBlogHandler(IApplicationDbContext db, IFileStorageService storage) : IRequestHandler<GetBlogQuery, object>
{
    public async Task<object> Handle(GetBlogQuery req, CancellationToken ct)
    {
        var posts = await db.BlogPosts.AsNoTracking().Where(p => p.IsPublished)
            .OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Order).ToListAsync(ct);
        return posts.Select(p => new
        {
            slug = p.Slug, category = p.Category, order = p.Order,
            date = p.PublishedAt!.Value.ToString("yyyy-MM-dd"),
            cover = p.Cover is null ? null : storage.GetSignedUrl(p.Cover),
            en = new { title = p.TitleEn, intro = p.IntroEn, body = p.BodyEn },
            fr = new { title = p.TitleFr, intro = p.IntroFr, body = p.BodyFr },
        }).ToArray();
    }
}

// ── GET /admin/blog, GET /admin/blog/{id} ─────────────────────────────────────

public record GetAdminBlogQuery : IRequest<object>;

public class GetAdminBlogHandler(IApplicationDbContext db, IFileStorageService storage, IWebsite website)
    : IRequestHandler<GetAdminBlogQuery, object>
{
    public async Task<object> Handle(GetAdminBlogQuery req, CancellationToken ct)
    {
        var rows = await db.BlogPosts.AsNoTracking()
            .Select(p => new { p.Id, p.Slug, p.Category, p.Cover, p.TitleEn, p.TitleFr, p.IsPublished, p.PublishedAt, p.UpdatedAt, p.UpdatedByName, p.Order,
                HasEn = p.TitleEn != "" && p.IntroEn != "" && p.BodyEn != "", HasFr = p.TitleFr != "" && p.IntroFr != "" && p.BodyFr != "" })
            .ToListAsync(ct);
        return AdminApiResponse.Ok(new
        {
            website = new { connected = website.Connected, url = website.Url },
            posts = rows.OrderBy(p => p.IsPublished).ThenByDescending(p => p.PublishedAt ?? p.UpdatedAt).ThenBy(p => p.Order).Select(p => new
            {
                id = p.Id, slug = p.Slug, category = p.Category, title_en = p.TitleEn, title_fr = p.TitleFr,
                cover_url = p.Cover is null ? null : storage.GetSignedUrl(p.Cover),
                is_published = p.IsPublished, published_at = p.PublishedAt, updated_at = p.UpdatedAt, updated_by = p.UpdatedByName,
                has_en = p.HasEn, has_fr = p.HasFr,
            }).ToArray(),
        });
    }
}

public record GetAdminBlogPostQuery(string Id) : IRequest<object?>;

public class GetAdminBlogPostHandler(IApplicationDbContext db, IFileStorageService storage) : IRequestHandler<GetAdminBlogPostQuery, object?>
{
    public async Task<object?> Handle(GetAdminBlogPostQuery req, CancellationToken ct)
        => await db.BlogPosts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == req.Id, ct) is { } p ? BlogShape.Full(p, storage) : null;
}

internal static class BlogShape
{
    public static object Full(BlogPost p, IFileStorageService storage) => new
    {
        id = p.Id, slug = p.Slug, category = p.Category, cover = p.Cover,
        cover_url = p.Cover is null ? null : storage.GetSignedUrl(p.Cover),
        en = new { title = p.TitleEn, intro = p.IntroEn, body = p.BodyEn },
        fr = new { title = p.TitleFr, intro = p.IntroFr, body = p.BodyFr },
        is_published = p.IsPublished, published_at = p.PublishedAt, updated_at = p.UpdatedAt, updated_by = p.UpdatedByName,
    };
}

// ── POST /admin/blog, PUT /admin/blog/{id} ────────────────────────────────────

/// <param name="Id">Null for a new post.</param>
/// <param name="SeenAt">When the text being changed was last saved, so a colleague's work is not overwritten.</param>
public record SaveBlogPostCommand(string? Id, string? Slug, string Category, string? Cover, BlogTexts En, BlogTexts Fr,
    bool Publish, DateTime? SeenAt, string StaffId, string StaffName) : IRequest<BlogResult>;

public class SaveBlogPostHandler(IApplicationDbContext db, IAuditService audit, IFileStorageService storage, IWebsite website)
    : IRequestHandler<SaveBlogPostCommand, BlogResult>
{
    public async Task<BlogResult> Handle(SaveBlogPostCommand cmd, CancellationToken ct)
    {
        static string T(string? s) => (s ?? "").Replace("\r", "").Trim();
        var (en, fr) = (new[] { T(cmd.En.Title), T(cmd.En.Intro), T(cmd.En.Body) }, new[] { T(cmd.Fr.Title), T(cmd.Fr.Intro), T(cmd.Fr.Body) });

        if (en[0] == "" && fr[0] == "") return new(false, "TITLE_REQUIRED");
        if (!BlogText.Categories.Contains(cmd.Category)) return new(false, "UNKNOWN_CATEGORY");
        if (cmd.Cover is not null && !BlogText.CoverShape().IsMatch(cmd.Cover)) return new(false, "BAD_COVER");
        foreach (var t in new[] { en, fr })
        {
            if (t[0].Length > 120 || t[0].Contains('\n')) return new(false, "TITLE_TOO_LONG");
            if (t[1].Length > 300) return new(false, "INTRO_TOO_LONG");
            if (t[2].Length > 40_000) return new(false, "TEXT_TOO_LONG");
            if (BlogText.Problem(string.Join('\n', t)) is { } bad) return new(false, bad.Code, What: bad.What);
        }
        if (cmd.Publish && en.Concat(fr).Any(s => s == "")) return new(false, "BOTH_LANGUAGES_REQUIRED");

        BlogPost? post;
        if (cmd.Id is null) db.BlogPosts.Add(post = new BlogPost());
        else
        {
            post = await db.BlogPosts.FirstOrDefaultAsync(p => p.Id == cmd.Id, ct);
            if (post is null) return new(false, "POST_NOT_FOUND");
            // JSON keeps fewer digits than the database, so compare to the millisecond.
            if (cmd.SeenAt is { } seen && Math.Abs((post.UpdatedAt - seen.ToUniversalTime()).TotalMilliseconds) > 1) return new(false, "CHANGED_BY_SOMEONE");
        }
        var was = post.IsPublished;
        // The website always has at least one story.
        if (was && !cmd.Publish && !await db.BlogPosts.AnyAsync(p => p.IsPublished && p.Id != post.Id, ct)) return new(false, "LAST_POST");

        var wanted = string.IsNullOrWhiteSpace(cmd.Slug) ? null : cmd.Slug.Trim().ToLowerInvariant();
        if (post.PublishedAt is null)
        {
            var slug = wanted ?? (post.Slug != "" ? post.Slug : BlogText.Slug(en[0] != "" ? en[0] : fr[0]));
            if (slug.Length > 80 || !BlogText.SlugShape().IsMatch(slug)) return new(false, "BAD_ADDRESS");
            if (await db.BlogPosts.AnyAsync(p => p.Slug == slug && p.Id != post.Id, ct)) return new(false, "ADDRESS_TAKEN");
            post.Slug = slug;
        }
        else if (wanted is not null && wanted != post.Slug) return new(false, "ADDRESS_FIXED");

        (post.TitleEn, post.IntroEn, post.BodyEn) = (en[0], en[1], en[2]);
        (post.TitleFr, post.IntroFr, post.BodyFr) = (fr[0], fr[1], fr[2]);
        (post.Category, post.Cover, post.IsPublished) = (cmd.Category, cmd.Cover, cmd.Publish);
        if (cmd.Publish) post.PublishedAt ??= DateTime.UtcNow;
        (post.UpdatedAt, post.UpdatedByName) = (DateTime.UtcNow, cmd.StaffName);

        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.BlogChange, "BlogPost", post.Id,
            reason: (was, cmd.Publish) switch { (false, true) => "Published", (true, false) => "Taken off the website", (true, true) => "Changed while published", _ => "Saved as draft" },
            after: new { post.Slug, post.TitleEn, post.TitleFr, post.IsPublished }, ct: ct);
        await db.SaveChangesAsync(ct);

        var update = was || cmd.Publish ? await website.RebuildAsync(ct) : "not_needed";
        return new(true, null, new { post = BlogShape.Full(post, storage), website = update });
    }
}

// ── DELETE /admin/blog/{id} ───────────────────────────────────────────────────
// Only drafts that never went out. A published post is taken off the website instead.

public record DeleteBlogPostCommand(string Id, string StaffId, string StaffName) : IRequest<BlogResult>;

public class DeleteBlogPostHandler(IApplicationDbContext db, IAuditService audit) : IRequestHandler<DeleteBlogPostCommand, BlogResult>
{
    public async Task<BlogResult> Handle(DeleteBlogPostCommand cmd, CancellationToken ct)
    {
        var post = await db.BlogPosts.FirstOrDefaultAsync(p => p.Id == cmd.Id, ct);
        if (post is null) return new(false, "POST_NOT_FOUND");
        if (post.PublishedAt is not null) return new(false, "ONLY_DRAFTS");
        db.BlogPosts.Remove(post);
        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.BlogChange, "BlogPost", post.Id,
            reason: "Draft deleted", before: new { post.Slug, post.TitleEn, post.TitleFr }, ct: ct);
        await db.SaveChangesAsync(ct);
        return new(true, null);
    }
}

// ── POST /admin/blog/cover ────────────────────────────────────────────────────

public record UploadBlogCoverCommand(byte[] File) : IRequest<BlogResult>;

public class UploadBlogCoverHandler(IFileStorageService storage) : IRequestHandler<UploadBlogCoverCommand, BlogResult>
{
    public const int MaxBytes = 5 * 1024 * 1024;

    public async Task<BlogResult> Handle(UploadBlogCoverCommand cmd, CancellationToken ct)
    {
        if (cmd.File.Length > MaxBytes) return new(false, "PICTURE_TOO_BIG");
        // Look inside the file: its name and type can say anything.
        var f = cmd.File;
        var (ext, type) = f switch
        {
            [0xFF, 0xD8, 0xFF, ..] => ("jpg", "image/jpeg"),
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => ("png", "image/png"),
            [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => ("webp", "image/webp"),
            _ => ("", ""),
        };
        if (ext == "") return new(false, "NOT_A_PICTURE");
        var key = $"blog/{Guid.NewGuid():N}.{ext}";
        using var stream = new MemoryStream(f);
        await storage.UploadAsync(stream, key, type, ct);
        return new(true, null, new { cover = key, cover_url = storage.GetSignedUrl(key) });
    }
}
