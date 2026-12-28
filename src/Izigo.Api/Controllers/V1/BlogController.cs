using Izigo.Application.Features.Blog;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Izigo.Api.Controllers.V1;

[Route("api/v1/blog")]
public class BlogController : BaseController
{
    /// <summary>Published articles in both languages. The website reads this when it is built.</summary>
    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct) => Ok(await Mediator.Send(new GetBlogQuery(), ct));
}
