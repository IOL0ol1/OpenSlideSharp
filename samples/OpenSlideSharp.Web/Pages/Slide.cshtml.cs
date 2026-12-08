using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace OpenSlideSharp.Web.Pages;

/// <summary>The viewer of one slide, with its associated images and properties.</summary>
public sealed class SlideModel(SlideSite site, SlideLibrary library) : PageModel
{
    /// <summary>The slide to show.</summary>
    public SlideView Slide { get; private set; } = null!;

    /// <summary>The viewer partial's model: the slide and the other slides of the session.</summary>
    public ViewerModel Viewer { get; private set; } = null!;

    /// <summary>Handles GET; the slide name is the path after <c>/slide/</c>.</summary>
    public IActionResult OnGet(string path)
    {
        SlideView? slide = site.Describe(path, Request);
        if (slide is null)
        {
            return NotFound();
        }

        Slide = slide;
        Viewer = new ViewerModel(slide, library.Slides.Where(s => s.Name != slide.Name).ToList());

        // The open dialog starts in the directory of the slide shown.
        ViewData["StartPath"] = slide.FilePath;
        return Page();
    }
}
