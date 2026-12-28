using Izigo.Domain.Common;

namespace Izigo.Domain.Entities;

/// <summary>An article on the public website, written in the dashboard in English and French.</summary>
public class BlogPost : BaseEntity
{
    /// <summary>The address: /blog/{slug}/. Fixed once published, so shared links keep working.</summary>
    public string Slug { get; set; } = string.Empty;
    public string Category { get; set; } = "news";
    /// <summary>File key of the picture. Empty: the website draws one.</summary>
    public string? Cover { get; set; }

    public string TitleEn { get; set; } = string.Empty;
    public string IntroEn { get; set; } = string.Empty;
    public string BodyEn { get; set; } = string.Empty;
    public string TitleFr { get; set; } = string.Empty;
    public string IntroFr { get; set; } = string.Empty;
    public string BodyFr { get; set; } = string.Empty;

    public bool IsPublished { get; set; }
    /// <summary>The first time it went out. This is the date readers see.</summary>
    public DateTime? PublishedAt { get; set; }
    /// <summary>Order among posts of the same day, lowest first.</summary>
    public int Order { get; set; }
    public string? UpdatedByName { get; set; }
}
