using System.Collections.Generic;

namespace SlideWall;

/// <summary>
/// A hidden extra: every so often a small picture (uploaded at /easteregg, which isn't linked anywhere)
/// pops in from the edge of a random screen for a few seconds and ducks back out.
/// The picture is kept in the data folder, not in the program.
/// </summary>
public sealed class PeekSettings
{
    public bool On { get; set; }
    /// <summary>About how often, in minutes (each wait is randomly 60-140% of this so it isn't predictable).</summary>
    public int EveryMinutes { get; set; } = 30;
    /// <summary>Height of the picture as a percent of the screen's height (9% is a couple of inches on a 55" TV).</summary>
    public int SizePercent { get; set; } = 9;
    /// <summary>Which edges it may come from: bottom, top, left, right.</summary>
    public List<string> Edges { get; set; } = new() { "bottom", "left", "right", "top" };
    /// <summary>File name of the uploaded picture in the data folder (empty = none yet).</summary>
    public string Image { get; set; } = "";

    public static readonly string[] AllEdges = { "bottom", "top", "left", "right" };
}
