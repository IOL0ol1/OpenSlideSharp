using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace OpenSlideSharp.Web.Pages;

/// <summary>
/// The viewer of the one slide in single-slide mode, or the slides of the session, with the ones of the directory
/// in directory mode.
/// </summary>
public sealed class IndexModel(SlideSite site, SlideLibrary library) : PageModel
{
    /// <summary>The slide to show, in single-slide mode.</summary>
    public SlideView? Slide { get; private set; }

    /// <summary>The viewer partial's model, in single-slide mode.</summary>
    public ViewerModel Viewer => new(Slide!, Slides.Where(s => s.Name != Slide!.Name).ToList());

    /// <summary>The slides opened in the session, which the page links to.</summary>
    public IReadOnlyList<OpenedSlide> Slides { get; private set; } = [];

    /// <summary>The slides to list, in directory mode.</summary>
    public IReadOnlyList<SlideNode> DirectorySlides { get; private set; } = [];

    /// <summary>Handles GET.</summary>
    public IActionResult OnGet()
    {
        Slides = library.Slides;
        if (site.IsSingle)
        {
            Slide = site.Describe(SlideSite.SingleName, Request);
            if (Slide is null)
            {
                return NotFound();
            }

            ViewData["StartPath"] = Slide.FilePath;
            return Page();
        }

        DirectorySlides = site.GetListing();

        // With nothing to show, the page starts with the dialog open.
        ViewData["OpenOnLoad"] = Slides.Count == 0 && DirectorySlides.Count == 0;
        return Page();
    }
}
