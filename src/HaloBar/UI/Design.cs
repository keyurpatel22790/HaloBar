namespace HaloBar.UI;

/// <summary>
/// The island's design tokens in one place: the type ramp, corner radii, spacing and the overlay
/// alphas used for fills. Drawing code pulls sizes and radii from here instead of sprinkling magic
/// numbers, so panels share one rhythm and the whole island can be retuned from a single file.
/// The values match the hand-tuned look HaloBar already had; this just names them.
/// </summary>
internal static class Design
{
    // ── Type ramp (DIPs). A small, deliberate set of sizes instead of a dozen near-duplicates. ──
    /// <summary>Empty-state headlines and the largest in-panel titles.</summary>
    public const float Display = 15f;
    /// <summary>A panel or section header's name.</summary>
    public const float Title = 14f;
    /// <summary>The dominant text size: row labels, list items, fields.</summary>
    public const float Body = 12.5f;
    /// <summary>Chips, buttons and secondary labels.</summary>
    public const float Label = 11.5f;
    /// <summary>Hints, meta, status lines and timestamps.</summary>
    public const float Caption = 10.5f;
    /// <summary>Tile captions and the smallest readable text.</summary>
    public const float Micro = 10f;

    // ── Corner radii. ──
    /// <summary>A full-size card or tile on a panel.</summary>
    public const float Card = 16f;
    /// <summary>A control tile or switch tile.</summary>
    public const float Tile = 14f;
    /// <summary>A rounded chip or pill button.</summary>
    public const float Chip = 11f;
    /// <summary>A list row's hover or selection fill.</summary>
    public const float Row = 10f;
    /// <summary>A small inset fill (swatch backing, header tile).</summary>
    public const float Inset = 9f;

    // ── Spacing. ──
    /// <summary>The margin from a panel's edge to its content.</summary>
    public const float Edge = 18f;
    /// <summary>The usual gap between tiles and cards.</summary>
    public const float Gap = 10f;
    /// <summary>A tight gap between chips and inline controls.</summary>
    public const float GapSm = 6f;
    /// <summary>The height of the tab-bar header above a panel's body.</summary>
    public const float HeaderH = 50f;

    // ── Overlay alphas, for Theme.Overlay(a): fills of the text colour at a set strength. ──
    /// <summary>A resting fill: a card or tile at rest.</summary>
    public const byte Hair = 14;
    /// <summary>A hovered fill.</summary>
    public const byte Hover = 22;
    /// <summary>A card's resting fill — a touch brighter than <see cref="Hair"/> so it reads as lifted.</summary>
    public const byte CardFill = 18;
    /// <summary>A card's hovered fill.</summary>
    public const byte CardHover = 26;
    /// <summary>The strength of a card's top highlight (brightest at the top edge, fading down).</summary>
    public const byte CardLift = 22;
    /// <summary>A pressed or selected fill.</summary>
    public const byte Active = 36;
    /// <summary>A slider or switch track.</summary>
    public const byte Track = 40;
}
