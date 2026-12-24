using System.Globalization;
using System.Numerics;

namespace Octopus.Core.Fleet;

/// <summary>Turns SVG path data into polygons, so every renderer only needs to fill polygons.</summary>
internal static class FleetPathParser
{
    private const int MaxLength = 4000;
    private const int MaxPoints = 4000;
    private const int CurveSteps = 12;

    public static bool TryFlatten(string? data, out Vector2[][] contours)
    {
        contours = [];
        if (string.IsNullOrWhiteSpace(data) || data.Length > MaxLength)
        {
            return false;
        }

        var reader = new Reader(data);
        var done = new List<Vector2[]>();
        var current = new List<Vector2>();
        Vector2 pen = default, start = default, control = default;
        var command = '\0';
        var previous = '\0';
        var total = 0;

        void Finish()
        {
            if (current.Count >= 3)
            {
                done.Add([.. current]);
            }

            current.Clear();
        }

        void Add(Vector2 point)
        {
            if (current.Count == 0)
            {
                current.Add(pen);
            }

            current.Add(point);
            total++;
        }

        while (!reader.AtEnd)
        {
            if (reader.TryCommand(out var next))
            {
                command = next;
            }
            else if (command is '\0' or 'Z' or 'z')
            {
                return false;
            }
            else if (command is 'M' or 'm')
            {
                command = command == 'M' ? 'L' : 'l';
            }

            var relative = char.IsLower(command);
            var origin = relative ? pen : Vector2.Zero;
            var kind = char.ToUpperInvariant(command);
            if (previous == '\0' && kind != 'M')
            {
                return false;
            }

            switch (kind)
            {
                case 'M':
                    if (!reader.TryPoint(out var move))
                    {
                        return false;
                    }

                    Finish();
                    pen = start = origin + move;
                    break;
                case 'L':
                    if (!reader.TryPoint(out var line))
                    {
                        return false;
                    }

                    Add(origin + line);
                    pen = origin + line;
                    break;
                case 'H':
                    if (!reader.TryNumber(out var x))
                    {
                        return false;
                    }

                    var horizontal = new Vector2(origin.X + x, pen.Y);
                    Add(horizontal);
                    pen = horizontal;
                    break;
                case 'V':
                    if (!reader.TryNumber(out var y))
                    {
                        return false;
                    }

                    var vertical = new Vector2(pen.X, origin.Y + y);
                    Add(vertical);
                    pen = vertical;
                    break;
                case 'C' or 'S':
                    var c1 = previous is 'C' or 'S' ? (2 * pen) - control : pen;
                    if (kind == 'C')
                    {
                        if (!reader.TryPoint(out var first))
                        {
                            return false;
                        }

                        c1 = origin + first;
                    }

                    if (!reader.TryPoint(out var c2) || !reader.TryPoint(out var cubicEnd))
                    {
                        return false;
                    }

                    c2 += origin;
                    cubicEnd += origin;
                    var from = pen;
                    for (var i = 1; i <= CurveSteps; i++)
                    {
                        float t = i / (float)CurveSteps, u = 1 - t;
                        Add((u * u * u * from) + (3 * u * u * t * c1) + (3 * u * t * t * c2) + (t * t * t * cubicEnd));
                    }

                    control = c2;
                    pen = cubicEnd;
                    break;
                case 'Q' or 'T':
                    var q = previous is 'Q' or 'T' ? (2 * pen) - control : pen;
                    if (kind == 'Q')
                    {
                        if (!reader.TryPoint(out var first))
                        {
                            return false;
                        }

                        q = origin + first;
                    }

                    if (!reader.TryPoint(out var quadEnd))
                    {
                        return false;
                    }

                    quadEnd += origin;
                    var quadFrom = pen;
                    for (var i = 1; i <= CurveSteps; i++)
                    {
                        float t = i / (float)CurveSteps, u = 1 - t;
                        Add((u * u * quadFrom) + (2 * u * t * q) + (t * t * quadEnd));
                    }

                    control = q;
                    pen = quadEnd;
                    break;
                case 'A':
                    if (!reader.TryNumber(out var rx) || !reader.TryNumber(out var ry) || !reader.TryNumber(out var angle)
                        || !reader.TryFlag(out var large) || !reader.TryFlag(out var sweep) || !reader.TryPoint(out var arcEnd))
                    {
                        return false;
                    }

                    arcEnd += origin;
                    foreach (var point in Arc(pen, arcEnd, MathF.Abs(rx), MathF.Abs(ry), angle * MathF.PI / 180, large, sweep))
                    {
                        Add(point);
                    }

                    pen = arcEnd;
                    break;
                case 'Z':
                    Finish();
                    pen = start;
                    break;
                default:
                    return false;
            }

            previous = kind;
            if (total > MaxPoints)
            {
                return false;
            }
        }

        Finish();
        contours = [.. done];
        return contours.Length > 0 && contours.All(static c => c.All(static p => float.IsFinite(p.X) && float.IsFinite(p.Y)));
    }

    // Endpoint to center conversion of the SVG specification (appendix B.2.4).
    private static IEnumerable<Vector2> Arc(Vector2 from, Vector2 to, float rx, float ry, float angle, bool large, bool sweep)
    {
        if (rx < 1e-4f || ry < 1e-4f || from == to)
        {
            yield return to;
            yield break;
        }

        var (sin, cos) = MathF.SinCos(angle);
        var half = (from - to) / 2;
        var p = new Vector2((cos * half.X) + (sin * half.Y), (cos * half.Y) - (sin * half.X));
        var lambda = (p.X * p.X / (rx * rx)) + (p.Y * p.Y / (ry * ry));
        if (lambda > 1)
        {
            var grow = MathF.Sqrt(lambda);
            rx *= grow;
            ry *= grow;
        }

        float a = rx * rx * p.Y * p.Y, b = ry * ry * p.X * p.X;
        var k = MathF.Sqrt(MathF.Max(0, ((rx * rx * ry * ry) - a - b) / (a + b))) * (large == sweep ? -1 : 1);
        var c = new Vector2(k * rx * p.Y / ry, -k * ry * p.X / rx);
        var middle = (from + to) / 2;
        var center = new Vector2((cos * c.X) - (sin * c.Y) + middle.X, (sin * c.X) + (cos * c.Y) + middle.Y);
        var first = MathF.Atan2((p.Y - c.Y) / ry, (p.X - c.X) / rx);
        var span = MathF.Atan2((-p.Y - c.Y) / ry, (-p.X - c.X) / rx) - first;
        if (sweep && span < 0)
        {
            span += MathF.Tau;
        }
        else if (!sweep && span > 0)
        {
            span -= MathF.Tau;
        }

        var steps = Math.Max(4, (int)MathF.Ceiling(MathF.Abs(span) / (MathF.PI / 12)));
        for (var i = 1; i < steps; i++)
        {
            var (s, o) = MathF.SinCos(first + (span * i / steps));
            yield return new Vector2(center.X + (cos * rx * o) - (sin * ry * s), center.Y + (sin * rx * o) + (cos * ry * s));
        }

        yield return to;
    }

    private struct Reader(string text)
    {
        private int _index;

        public bool AtEnd
        {
            get
            {
                Skip();
                return _index >= text.Length;
            }
        }

        public bool TryCommand(out char command)
        {
            Skip();
            command = _index < text.Length ? text[_index] : '\0';
            if (!char.IsAsciiLetter(command))
            {
                return false;
            }

            _index++;
            return true;
        }

        public bool TryPoint(out Vector2 point)
        {
            point = default;
            if (!TryNumber(out var x) || !TryNumber(out var y))
            {
                return false;
            }

            point = new Vector2(x, y);
            return true;
        }

        // Arc flags may be written without a separator ("a4 4 0 00.6-7.9").
        public bool TryFlag(out bool flag)
        {
            Skip();
            flag = _index < text.Length && text[_index] == '1';
            if (_index >= text.Length || text[_index] is not ('0' or '1'))
            {
                return false;
            }

            _index++;
            return true;
        }

        public bool TryNumber(out float value)
        {
            Skip();
            var start = _index;
            if (_index < text.Length && text[_index] is '+' or '-')
            {
                _index++;
            }

            var dot = false;
            while (_index < text.Length && (char.IsAsciiDigit(text[_index]) || (text[_index] == '.' && !dot)))
            {
                dot |= text[_index++] == '.';
            }

            if (_index > start && _index + 1 < text.Length && text[_index] is 'e' or 'E'
                && (char.IsAsciiDigit(text[_index + 1]) || (_index + 2 < text.Length && text[_index + 1] is '+' or '-' && char.IsAsciiDigit(text[_index + 2]))))
            {
                _index += 2;
                while (_index < text.Length && char.IsAsciiDigit(text[_index]))
                {
                    _index++;
                }
            }

            return float.TryParse(text.AsSpan(start, _index - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
        }

        private void Skip()
        {
            while (_index < text.Length && (char.IsWhiteSpace(text[_index]) || text[_index] == ','))
            {
                _index++;
            }
        }
    }
}
