namespace Octopus.Core.Bots;

/// <summary>Named theme-aware Bloub color swatch with canonical Light/Dark hex values matching <c>AwA.Bloub</c>.</summary>
public sealed record BotBloubColorSwatch(string Key, string LabelEn, string LabelZh, string LightHex, string DarkHex);

/// <summary>Named Bloub option entry (shape, material, or expression) for avatar pickers.</summary>
public sealed record BotBloubOption(string Key, string LabelEn, string LabelZh);

/// <summary>
/// UI-free specification of a Bot's <c>AwA.Bloub</c> avatar appearance, encoded into <see cref="BotDefinition.Icon"/>
/// as <c>bloub:&lt;shape&gt;:&lt;material&gt;:&lt;expression&gt;[:&lt;colorKey&gt;]</c> so it travels cleanly through
/// existing JSON storage, share links, and remote RPC payloads without breaking older clients.
/// </summary>
public sealed record BotAvatarSpec(
    string Shape,
    string Material,
    string Expression,
    string? ColorKey,
    string ColorHex)
{
    public const string Prefix = "bloub:";
    public const string DefaultShape = "octopus";
    public const string DefaultMaterial = "flat";
    public const string DefaultExpression = "natural";
    public const string DefaultColorHex = "#fe6a10";
    public const string DefaultOctopusIcon = "app-logo";

    public static IReadOnlyList<BotBloubOption> Shapes { get; } =
    [
        new("octopus", "Octopus", "章鱼"),
        new("cloud", "Cloud", "云朵"),
        new("squircle", "Squircle", "方圆"),
        new("ghost", "Ghost", "幽灵"),
        new("spark", "Spark", "星芒"),
        new("flower", "Flower", "花朵"),
        new("circle", "Circle", "圆球"),
        new("pebble", "Pebble", "鹅卵石"),
        new("droplet", "Droplet", "水滴"),
        new("hexagon", "Hexagon", "六边形"),
        new("diamond", "Diamond", "菱形"),
        new("capsule", "Capsule", "胶囊"),
        new("pentagon", "Pentagon", "五边形"),
        new("triangle", "Triangle", "三角"),
    ];

    public static IReadOnlyList<BotBloubOption> Materials { get; } =
    [
        new("flat", "Flat", "扁平"),
        new("plush", "Plush", "毛绒"),
        new("sticker", "Sticker", "贴纸"),
        new("matrix", "Matrix", "点阵"),
    ];

    public static IReadOnlyList<BotBloubOption> Expressions { get; } =
    [
        new("natural", "Natural", "自然"),
        new("smile", "Smile", "微笑"),
        new("curious", "Curious", "好奇"),
        new("focus", "Focus", "专注"),
        new("surprise", "Surprise", "惊讶"),
        new("unsure", "Unsure", "疑惑"),
        new("concern", "Concern", "关切"),
        new("firm", "Firm", "坚定"),
        new("drowsy", "Drowsy", "慵懒"),
    ];

    public static IReadOnlyList<BotBloubColorSwatch> Palette { get; } =
    [
        new("orange", "Orange", "活力橙", "#fe6a10", "#fd690d"),
        new("blue", "Blue", "晴空蓝", "#1e86fc", "#1f87fc"),
        new("purple", "Purple", "暮光紫", "#905afa", "#935efd"),
        new("turquoise", "Turquoise", "青碧", "#15b8a3", "#15baa6"),
        new("green", "Green", "翠绿", "#13c16f", "#13c16f"),
        new("amber", "Amber", "琥珀", "#f69312", "#f79411"),
        new("red", "Red", "绯红", "#fb2c3f", "#fe3342"),
        new("pink", "Pink", "樱粉", "#f93498", "#fd369b"),
        new("brown", "Brown", "焦糖", "#a16c39", "#a36e3a"),
        new("gray", "Gray", "中性灰", "#959595", "#777777"),
        new("ink", "Ink", "水墨", "#18181b", "#ffffff"),
    ];

    private static readonly HashSet<string> ShapeSet = new(Shapes.Select(static s => s.Key), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> MaterialSet = new(Materials.Select(static m => m.Key), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ExpressionSet = new(Expressions.Select(static e => e.Key), StringComparer.OrdinalIgnoreCase);

    /// <summary>Formats this Bloub specification into a compact <see cref="BotDefinition.Icon"/> value.</summary>
    public string FormatIcon()
    {
        var shape = NormalizeShape(Shape);
        var material = NormalizeMaterial(Material);
        var expression = NormalizeExpression(Expression);
        var colorKey = NormalizeColorKey(ColorKey);
        return colorKey is null
            ? $"{Prefix}{shape}:{material}:{expression}"
            : $"{Prefix}{shape}:{material}:{expression}:{colorKey}";
    }

    /// <summary>Formats a localized human-readable summary such as <c>幽灵 · 毛绒 · 微笑</c> or <c>Ghost · Plush · Smile</c>.</summary>
    public string FormatSummary(bool isZh)
    {
        var shapeLabel = FindOptionLabel(Shapes, Shape, isZh);
        var materialLabel = FindOptionLabel(Materials, Material, isZh);
        var expressionLabel = FindOptionLabel(Expressions, Expression, isZh);
        return $"{shapeLabel} · {materialLabel} · {expressionLabel}";
    }

    private static string FindOptionLabel(IReadOnlyList<BotBloubOption> list, string key, bool isZh)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return isZh ? list[i].LabelZh : list[i].LabelEn;
            }
        }

        return key;
    }

    /// <summary>Returns true when <paramref name="icon"/> is an explicit <c>bloub:...</c> specification.</summary>
    public static bool IsBloubIcon(string? icon) =>
        !string.IsNullOrWhiteSpace(icon)
        && icon.TrimStart().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves any Bot's <c>Icon</c> and <c>Color</c> into a complete <see cref="BotAvatarSpec"/>.
    /// Explicit <c>bloub:...</c> icons are parsed directly; default Octopus bots resolve to the Octopus shape;
    /// legacy Lucide icon names map to fitting Bloub shapes; unspecified bots receive a deterministic shape.
    /// </summary>
    public static BotAvatarSpec Resolve(
        string? icon,
        string? color,
        string? botId = null,
        string? botName = null,
        string? slug = null)
    {
        var trimmedIcon = icon?.Trim();
        var hasValidHex = TryNormalizeHex(color, out var normalizedHex);
        var matchedSwatch = hasValidHex ? FindSwatchByHex(normalizedHex) : FindSwatchByKey(color);

        if (IsBloubIcon(trimmedIcon))
        {
            var payload = trimmedIcon![Prefix.Length..];
            var parts = payload.Split(':', StringSplitOptions.TrimEntries);
            var shape = parts.Length > 0 && ShapeSet.Contains(parts[0])
                ? parts[0].ToLowerInvariant()
                : DefaultShape;
            var material = parts.Length > 1 && MaterialSet.Contains(parts[1])
                ? parts[1].ToLowerInvariant()
                : DefaultMaterial;
            var expression = parts.Length > 2 && ExpressionSet.Contains(parts[2])
                ? parts[2].ToLowerInvariant()
                : DefaultExpression;
            var explicitColorKey = parts.Length > 3 ? NormalizeColorKey(parts[3]) : null;

            var colorKey = explicitColorKey ?? matchedSwatch?.Key;
            var colorHex = hasValidHex
                ? normalizedHex
                : (FindSwatchByKey(colorKey)?.LightHex ?? DefaultColorHex);

            // When user manually typed a custom hex that does not match the named swatch, drop the stale named key.
            if (explicitColorKey is not null
                && hasValidHex
                && FindSwatchByKey(explicitColorKey) is { } explicitSwatch
                && !MatchesSwatchHex(explicitSwatch, normalizedHex))
            {
                colorKey = matchedSwatch?.Key;
            }

            return new BotAvatarSpec(shape, material, expression, colorKey, colorHex);
        }

        var isDefaultOctopus = string.Equals(trimmedIcon, DefaultOctopusIcon, StringComparison.OrdinalIgnoreCase)
            || string.Equals(slug?.Trim(), "octopus", StringComparison.OrdinalIgnoreCase)
            || string.Equals(botName?.Trim(), "Octopus", StringComparison.OrdinalIgnoreCase);

        if (isDefaultOctopus)
        {
            var hex = hasValidHex ? normalizedHex : DefaultColorHex;
            var key = hasValidHex
                ? (string.Equals(normalizedHex, "#f97316", StringComparison.OrdinalIgnoreCase) ? "orange" : matchedSwatch?.Key)
                : "orange";
            return new BotAvatarSpec(DefaultShape, DefaultMaterial, DefaultExpression, key, hex);
        }

        var resolvedShape = MapLegacyIconToShape(trimmedIcon) ?? DeterministicShape(botId, botName);
        var resolvedHex = hasValidHex ? normalizedHex : (matchedSwatch?.LightHex ?? "#5b5bd6");
        var resolvedColorKey = matchedSwatch?.Key;
        return new BotAvatarSpec(resolvedShape, DefaultMaterial, DefaultExpression, resolvedColorKey, resolvedHex);
    }

    /// <summary>Creates a deterministic starter Bloub spec for a built-in Bot template.</summary>
    public static BotAvatarSpec ForTemplate(string? templateId, string? fallbackColor = null)
    {
        var key = (templateId ?? string.Empty).Trim().ToLowerInvariant();
        return key switch
        {
            "pr" => new("hexagon", "flat", "focus", "blue", "#1e86fc"),
            "ci" => new("squircle", "matrix", "curious", "orange", "#fe6a10"),
            "daily" => new("flower", "flat", "smile", "green", "#13c16f"),
            "product" => new("spark", "flat", "smile", "purple", "#905afa"),
            "architecture" => new("diamond", "sticker", "focus", "turquoise", "#15b8a3"),
            "qa" => new("pentagon", "flat", "firm", "amber", "#f69312"),
            "research" => new("cloud", "plush", "curious", "pink", "#f93498"),
            "octopus-default" => new("octopus", "flat", "natural", "orange", "#fe6a10"),
            _ => Resolve(null, fallbackColor ?? "#905afa", botId: "template:blank", botName: "Octopus", slug: "octopus"),
        };
    }

    /// <summary>Generates a randomized Bloub avatar specification.</summary>
    public static BotAvatarSpec Randomize(Random? random = null)
    {
        var rng = random ?? Random.Shared;
        var shape = Shapes[rng.Next(Shapes.Count)].Key;
        var material = Materials[rng.Next(Materials.Count)].Key;
        var expression = Expressions[rng.Next(Expressions.Count)].Key;
        var swatch = Palette[rng.Next(Palette.Count)];
        return new BotAvatarSpec(shape, material, expression, swatch.Key, swatch.LightHex);
    }

    /// <summary>Normalizes a <c>#rgb</c> or <c>#rrggbb</c> hex string into lowercase <c>#rrggbb</c>.</summary>
    public static bool TryNormalizeHex(string? raw, out string hex)
    {
        hex = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var s = raw.Trim();
        if (s.StartsWith('#'))
        {
            s = s[1..];
        }

        if (s.Length == 3)
        {
            if (!IsHexString(s))
            {
                return false;
            }

            hex = string.Create(7, s, static (span, src) =>
            {
                span[0] = '#';
                span[1] = char.ToLowerInvariant(src[0]);
                span[2] = char.ToLowerInvariant(src[0]);
                span[3] = char.ToLowerInvariant(src[1]);
                span[4] = char.ToLowerInvariant(src[1]);
                span[5] = char.ToLowerInvariant(src[2]);
                span[6] = char.ToLowerInvariant(src[2]);
            });
            return true;
        }

        if (s.Length == 6 && IsHexString(s))
        {
            hex = "#" + s.ToLowerInvariant();
            return true;
        }

        return false;
    }

    public static BotBloubColorSwatch? FindSwatchByKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var trimmed = key.Trim();
        for (var i = 0; i < Palette.Count; i++)
        {
            if (string.Equals(Palette[i].Key, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return Palette[i];
            }
        }

        return null;
    }

    public static BotBloubColorSwatch? FindSwatchByHex(string? hex)
    {
        if (!TryNormalizeHex(hex, out var normalized))
        {
            return null;
        }

        for (var i = 0; i < Palette.Count; i++)
        {
            if (MatchesSwatchHex(Palette[i], normalized))
            {
                return Palette[i];
            }
        }

        return null;
    }

    public static string NormalizeShape(string? shape) =>
        !string.IsNullOrWhiteSpace(shape) && ShapeSet.Contains(shape.Trim())
            ? shape.Trim().ToLowerInvariant()
            : DefaultShape;

    public static string NormalizeMaterial(string? material) =>
        !string.IsNullOrWhiteSpace(material) && MaterialSet.Contains(material.Trim())
            ? material.Trim().ToLowerInvariant()
            : DefaultMaterial;

    public static string NormalizeExpression(string? expression) =>
        !string.IsNullOrWhiteSpace(expression) && ExpressionSet.Contains(expression.Trim())
            ? expression.Trim().ToLowerInvariant()
            : DefaultExpression;

    public static string? NormalizeColorKey(string? colorKey) =>
        FindSwatchByKey(colorKey)?.Key;

    private static bool MatchesSwatchHex(BotBloubColorSwatch swatch, string normalizedHex) =>
        string.Equals(swatch.LightHex, normalizedHex, StringComparison.OrdinalIgnoreCase)
        || string.Equals(swatch.DarkHex, normalizedHex, StringComparison.OrdinalIgnoreCase)
        || (string.Equals(swatch.Key, "ink", StringComparison.Ordinal)
            && (string.Equals(normalizedHex, "#000000", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedHex, "#1e293b", StringComparison.OrdinalIgnoreCase)));

    private static string? MapLegacyIconToShape(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return null;
        }

        var key = icon.Trim();
        if (key.StartsWith("lucide:", StringComparison.OrdinalIgnoreCase))
        {
            key = key["lucide:".Length..];
        }

        return key.ToLowerInvariant() switch
        {
            "bot" => "octopus",
            "sparkles" => "spark",
            "cat" => "pebble",
            "dog" => "cloud",
            "bird" => "flower",
            "bug" => "ghost",
            "cpu" => "hexagon",
            "terminal" => "squircle",
            "shield" => "pentagon",
            "compass" => "circle",
            "flame" => "droplet",
            "gitpullrequest" or "git-pull-request" => "diamond",
            "activity" => "squircle",
            "calendarclock" or "calendar-clock" => "capsule",
            _ => null,
        };
    }

    private static string DeterministicShape(string? botId, string? botName)
    {
        var seed = !string.IsNullOrWhiteSpace(botId) ? botId.Trim() : (botName?.Trim() ?? string.Empty);
        if (seed.Length == 0)
        {
            return DefaultShape;
        }

        // Stable FNV-1a 32-bit hash so the same Bot resolves to the same Bloub shape across processes and platforms.
        var hash = 2166136261u;
        for (var i = 0; i < seed.Length; i++)
        {
            hash ^= seed[i];
            hash *= 16777619u;
        }

        var index = (int)(hash % (uint)Shapes.Count);
        return Shapes[index].Key;
    }

    private static bool IsHexString(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }
}
