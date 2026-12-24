using AwAUI.Svg;

namespace Octopus.Mobile.Common.Ui;

/// <summary>Lucide glyphs the phone uses that <c>AwA.Arc.ArcIcons</c> does not carry, drawn with the same stroke (ISC license).</summary>
public static class LucideGlyphs
{
    public static SvgDocument AudioLines { get; } = Stroked(
        "M2 10v3 M6 6v11 M10 3v18 M14 8v7 M18 5v13 M22 10v3");

    public static SvgDocument Bot { get; } = Stroked(
        "M12 8V4H8 M6 8h12a2 2 0 0 1 2 2v8a2 2 0 0 1 -2 2h-12a2 2 0 0 1 -2 -2v-8a2 2 0 0 1 2 -2z M2 14h2 M20 14h2 M15 13v2 "
        + "M9 13v2");

    public static SvgDocument Files { get; } = Stroked(
        "M15 2h-4a2 2 0 0 0-2 2v11a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V8 "
        + "M16.706 2.706A2.4 2.4 0 0 0 15 2v5a1 1 0 0 0 1 1h5a2.4 2.4 0 0 0-.706-1.706z "
        + "M5 7a2 2 0 0 0-2 2v11a2 2 0 0 0 2 2h8a2 2 0 0 0 1.732-1");

    public static SvgDocument Film { get; } = Stroked(
        "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1 -2 2h-14a2 2 0 0 1 -2 -2v-14a2 2 0 0 1 2 -2z M7 3v18 M3 7.5h4 M3 12h18 M3 16.5h4 "
        + "M17 3v18 M17 7.5h4 M17 16.5h4");

    public static SvgDocument FolderPlus { get; } = Stroked(
        "M12 10v6 M9 13h6 "
        + "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2z");

    public static SvgDocument Flame { get; } = Stroked(
        "M12 3q1 4 4 6.5t3 5.5a1 1 0 0 1-14 0 5 5 0 0 1 1-3 1 1 0 0 0 5 0c0-2-1.5-3-1.5-5q0-2 2.5-4");

    public static SvgDocument FlaskConical { get; } = Stroked(
        "M14 2v6a2 2 0 0 0 .245.96l5.51 10.08A2 2 0 0 1 18 22H6a2 2 0 0 1-1.755-2.96l5.51-10.08A2 2 0 0 0 10 8V2 "
        + "M6.453 15h11.094 M8.5 2h7");

    public static SvgDocument Gamepad2 { get; } = Stroked(
        "M6 11L10 11 M8 9L8 13 M15 12L15.01 12 M18 10L18.01 10 "
        + "M17.32 5H6.68a4 4 0 0 0-3.978 3.59c-.006.052-.01.101-.017.152C2.604 9.416 2 14.456 2 16a3 3 0 0 0 3 3c1 0 1.5-.5 2-1l1.414-1.414A2 2 0 0 1 9.828 16h4.344a2 2 0 0 1 1.414.586L17 18c.5.5 1 1 2 1a3 3 0 0 0 3-3c0-1.545-.604-6.584-.685-7.258-.007-.05-.011-.1-.017-.151A4 4 0 0 0 17.32 5z");

    public static SvgDocument Leaf { get; } = Stroked(
        "M11 20a10 10 0 0010-10 25.9 25.9 0 00-1.04-7.281 1 1 0 00-1.755-.325C15.833 5.5 13 5.5 9.8 6.1A7 7 0 0011 20 "
        + "M2 21a5 5 0 012.911-4.544C7.613 15.212 8.351 15.24 11 13");

    public static SvgDocument MessagesSquare { get; } = Stroked(
        "M16 10a2 2 0 0 1-2 2H6.828a2 2 0 0 0-1.414.586l-2.202 2.202A.71.71 0 0 1 2 14.286V4a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2z "
        + "M20 9a2 2 0 0 1 2 2v10.286a.71.71 0 0 1-1.212.502l-2.202-2.202A2 2 0 0 0 17.172 19H10a2 2 0 0 1-2-2v-1");

    public static SvgDocument Plug { get; } = Stroked(
        "M12 22v-5 M15 8V2 M17 8a1 1 0 0 1 1 1v4a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V9a1 1 0 0 1 1-1z M9 8V2");

    public static SvgDocument Puzzle { get; } = Stroked(
        "M15.39 4.39a1 1 0 0 0 1.68-.474 2.5 2.5 0 1 1 3.014 3.015 1 1 0 0 0-.474 1.68l1.683 1.682a2.414 2.414 0 0 1 0 3.414L19.61 15.39a1 1 0 0 1-1.68-.474 2.5 2.5 0 1 0-3.014 3.015 1 1 0 0 1 .474 1.68l-1.683 1.682a2.414 2.414 0 0 1-3.414 0L8.61 19.61a1 1 0 0 0-1.68.474 2.5 2.5 0 1 1-3.014-3.015 1 1 0 0 0 .474-1.68l-1.683-1.682a2.414 2.414 0 0 1 0-3.414L4.39 8.61a1 1 0 0 1 1.68.474 2.5 2.5 0 1 0 3.014-3.015 1 1 0 0 1-.474-1.68l1.683-1.682a2.414 2.414 0 0 1 3.414 0z");

    public static SvgDocument Rocket { get; } = Stroked(
        "M12 15v5s3.03-.55 4-2c1.08-1.62 0-5 0-5 "
        + "M4.5 16.5c-1.5 1.26-2 5-2 5s3.74-.5 5-2c.71-.84.7-2.13-.09-2.91a2.18 2.18 0 0 0-2.91-.09 "
        + "M9 12a22 22 0 0 1 2-3.95A12.88 12.88 0 0 1 22 2c0 2.72-.78 7.5-6 11a22.4 22.4 0 0 1-4 2z "
        + "M9 12H4s.55-3.03 2-4c1.62-1.08 5 .05 5 .05");

    public static SvgDocument ShieldAlert { get; } = Stroked(
        "M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z "
        + "M12 8v4 M12 16h.01");

    public static SvgDocument ShieldX { get; } = Stroked(
        "M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z "
        + "M14.5 9.5l-5 5 M9.5 9.5l5 5");

    public static SvgDocument SquareCheck { get; } = Stroked(
        "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1 -2 2h-14a2 2 0 0 1 -2 -2v-14a2 2 0 0 1 2 -2z M9 12l2 2l4 -4");

    public static SvgDocument Wallet { get; } = Stroked(
        "M19 7V4a1 1 0 0 0-1-1H5a2 2 0 0 0 0 4h15a1 1 0 0 1 1 1v4h-3a2 2 0 0 0 0 4h3a1 1 0 0 0 1-1v-2a1 1 0 0 0-1-1 "
        + "M3 5v14a2 2 0 0 0 2 2h15a1 1 0 0 0 1-1v-4");

    public static SvgDocument WrapText { get; } = Stroked(
        "M16 16l-3 3l3 3 M3 12h14.5a1 1 0 0 1 0 7H13 M3 19h6 M3 5h18");

    public static SvgDocument Maximize { get; } = Stroked(
        "M8 3H5a2 2 0 0 0-2 2v3 M21 8V5a2 2 0 0 0-2-2h-3 M3 16v3a2 2 0 0 0 2 2h3 M16 21h3a2 2 0 0 0 2-2v-3");

    public static SvgDocument Minimize { get; } = Stroked(
        "M8 3v3a2 2 0 0 1-2 2H3 M21 8h-3a2 2 0 0 1-2-2V3 M3 16h3a2 2 0 0 1 2 2v3 M16 21v-3a2 2 0 0 1 2-2h3");

    /// <summary>A 24x24 outline icon in <c>currentColor</c> from raw path data.</summary>
    public static SvgDocument Stroked(string pathData) => SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" fill=\"none\" "
        + "stroke=\"currentColor\" stroke-width=\"1.75\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\""
        + pathData + "\"/></svg>");
}
