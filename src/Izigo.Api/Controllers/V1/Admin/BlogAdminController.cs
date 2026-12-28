using Izigo.Application.Features.Blog;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Izigo.Api.Controllers.V1.Admin;

/// <summary>Articles on the public website.</summary>
[Authorize(Policy = "AdminPolicy")]
[Route("api/v1/admin/blog")]
public class BlogAdminController : AdminBaseController
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
        => CheckPermission("content.view") ?? Ok(await Mediator.Send(new GetAdminBlogQuery(), ct));

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        if (CheckPermission("content.view") is { } no) return no;
        return await Mediator.Send(new GetAdminBlogPostQuery(id), ct) is { } post
            ? Ok(new { success = true, data = post }) : Answer(new(false, "POST_NOT_FOUND"));
    }

    [HttpPost]
    public Task<IActionResult> Create([FromBody] SaveBlogPostRequest req, CancellationToken ct) => Save(null, req, ct);

    [HttpPut("{id}")]
    public Task<IActionResult> Update(string id, [FromBody] SaveBlogPostRequest req, CancellationToken ct) => Save(id, req, ct);

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
        => CheckPermission("content.write") ?? Answer(await Mediator.Send(new DeleteBlogPostCommand(id, StaffId, CurrentStaff.Email ?? StaffId), ct));

    [HttpPost("cover")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<IActionResult> Cover(IFormFile? file, CancellationToken ct)
    {
        if (CheckPermission("content.write") is { } no) return no;
        if (file is null) return Answer(new(false, "NOT_A_PICTURE"));
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return Answer(await Mediator.Send(new UploadBlogCoverCommand(ms.ToArray()), ct));
    }

    private async Task<IActionResult> Save(string? id, SaveBlogPostRequest req, CancellationToken ct)
        => CheckPermission("content.write") ?? Answer(await Mediator.Send(new SaveBlogPostCommand(id, req.Slug, req.Category ?? "", req.Cover,
            req.En ?? new(null, null, null), req.Fr ?? new(null, null, null), req.Publish, req.SeenAt, StaffId, CurrentStaff.Email ?? StaffId), ct));

    private IActionResult Answer(BlogResult r) => r.ErrorCode switch
    {
        null => Ok(new { success = true, data = r.Data }),
        "POST_NOT_FOUND" => NotFound(Error(r)),
        "CHANGED_BY_SOMEONE" => Conflict(Error(r)),
        _ => UnprocessableEntity(Error(r)),
    };

    private static object Error(BlogResult r) => new { success = false, error = new { code = r.ErrorCode, message = r.What } };
}

public record SaveBlogPostRequest(string? Slug, string? Category, string? Cover, BlogTexts? En, BlogTexts? Fr, bool Publish, DateTime? SeenAt);
