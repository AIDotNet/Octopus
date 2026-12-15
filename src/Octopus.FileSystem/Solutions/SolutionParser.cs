using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Octopus.FileSystem.Solutions;

public static partial class SolutionParser
{
    public const string SolutionFolderTypeId = "2150E333-8FDC-42A3-9474-1A3956D46DE8";

    private const string CSharpProjectTypeId = "FAE04EC0-301F-11D3-BF4B-00C04F79EFBC";
    private const string FSharpProjectTypeId = "F2A71F9B-5D33-465A-A702-920D77279786";
    private const string VisualBasicProjectTypeId = "F184B08F-C81C-45F6-A57F-5ABD9991F28F";
    private const string CppProjectTypeId = "8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942";

    public static SolutionDocument Parse(string solutionPath, string content)
    {
        ArgumentNullException.ThrowIfNull(solutionPath);
        ArgumentNullException.ThrowIfNull(content);

        var cleanedContent = content.TrimStart('\uFEFF');
        var isSlnx = solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            || cleanedContent.TrimStart().StartsWith('<');

        return isSlnx
            ? ParseSlnx(solutionPath, cleanedContent)
            : ParseSln(solutionPath, cleanedContent);
    }

    private static SolutionDocument ParseSlnx(string solutionPath, string content)
    {
        var name = GetFileNameWithoutExtension(solutionPath);
        if (string.IsNullOrWhiteSpace(content))
        {
            return new SolutionDocument(solutionPath, name, [], []);
        }

        var solutionDir = GetDirectoryName(solutionPath);
        var doc = XDocument.Parse(content);
        var root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "Solution", StringComparison.OrdinalIgnoreCase))
        {
            return new SolutionDocument(solutionPath, name, [], []);
        }

        var foldersById = new Dictionary<string, MutableFolder>(StringComparer.OrdinalIgnoreCase);
        var folderOrder = new List<MutableFolder>();
        var projects = new List<SolutionProject>();

        ParseSlnxContainer(root, parentFolderId: null, solutionDir, foldersById, folderOrder, projects);

        var folders = folderOrder
            .Select(f => new SolutionFolder(f.Id, f.Name, f.ParentId, f.Items))
            .ToArray();

        return new SolutionDocument(solutionPath, name, folders, projects);
    }

    private static void ParseSlnxContainer(
        XElement container,
        string? parentFolderId,
        string solutionDir,
        Dictionary<string, MutableFolder> foldersById,
        List<MutableFolder> folderOrder,
        List<SolutionProject> projects)
    {
        foreach (var element in container.Elements())
        {
            var localName = element.Name.LocalName;
            if (string.Equals(localName, "Folder", StringComparison.OrdinalIgnoreCase))
            {
                var rawName = GetAttributeValue(element, "Name");
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    continue;
                }

                var folder = EnsureSlnxFolderHierarchy(rawName, parentFolderId, foldersById, folderOrder);
                if (folder is not null)
                {
                    ParseSlnxContainer(element, folder.Id, solutionDir, foldersById, folderOrder, projects);
                }
            }
            else if (string.Equals(localName, "Project", StringComparison.OrdinalIgnoreCase))
            {
                var rawPath = GetAttributeValue(element, "Path");
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                var relativePath = NormalizeRelativePath(rawPath);
                var fullPath = ResolvePath(solutionDir, rawPath);
                var projectName = GetFileNameWithoutExtension(relativePath);
                var explicitId = GetAttributeValue(element, "Id");
                var id = string.IsNullOrWhiteSpace(explicitId) ? relativePath : NormalizeGuid(explicitId);
                var explicitType = GetAttributeValue(element, "Type");
                var typeId = string.IsNullOrWhiteSpace(explicitType)
                    ? InferProjectTypeId(relativePath)
                    : explicitType.Trim();

                projects.Add(new SolutionProject(id, projectName, relativePath, fullPath, parentFolderId, typeId));
            }
            else if (string.Equals(localName, "File", StringComparison.OrdinalIgnoreCase))
            {
                if (parentFolderId is null || !foldersById.TryGetValue(parentFolderId, out var currentFolder))
                {
                    continue;
                }

                var rawPath = GetAttributeValue(element, "Path");
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                var resolvedItem = ResolvePath(solutionDir, rawPath);
                currentFolder.AddItem(resolvedItem);
            }
        }
    }

    private static MutableFolder? EnsureSlnxFolderHierarchy(
        string rawName,
        string? parentFolderId,
        Dictionary<string, MutableFolder> foldersById,
        List<MutableFolder> folderOrder)
    {
        var normalized = rawName.Trim().Replace('\\', '/');
        var isRooted = normalized.StartsWith('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        var currentParentId = isRooted ? null : parentFolderId;
        var currentPrefix = isRooted || parentFolderId is null
            ? "/"
            : parentFolderId;

        MutableFolder? current = null;
        foreach (var segment in segments)
        {
            var id = $"{currentPrefix}{segment}/";
            if (!foldersById.TryGetValue(id, out current))
            {
                current = new MutableFolder(id, segment, currentParentId);
                foldersById[id] = current;
                folderOrder.Add(current);
            }

            currentParentId = current.Id;
            currentPrefix = current.Id;
        }

        return current;
    }

    private static SolutionDocument ParseSln(string solutionPath, string content)
    {
        var name = GetFileNameWithoutExtension(solutionPath);
        if (string.IsNullOrWhiteSpace(content))
        {
            return new SolutionDocument(solutionPath, name, [], []);
        }

        var solutionDir = GetDirectoryName(solutionPath);
        var rawEntries = new List<RawSlnEntry>();
        var nestedProjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        RawSlnEntry? currentEntry = null;
        var inSolutionItems = false;
        var inNestedProjects = false;

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (currentEntry is not null)
            {
                if (line.Equals("EndProject", StringComparison.OrdinalIgnoreCase))
                {
                    currentEntry = null;
                    inSolutionItems = false;
                    continue;
                }

                if (inSolutionItems)
                {
                    if (line.Equals("EndProjectSection", StringComparison.OrdinalIgnoreCase))
                    {
                        inSolutionItems = false;
                        continue;
                    }

                    var eqIndex = line.IndexOf('=');
                    var itemRawPath = eqIndex >= 0 ? line[..eqIndex].Trim() : line;
                    if (!string.IsNullOrWhiteSpace(itemRawPath))
                    {
                        var resolvedItem = ResolvePath(solutionDir, itemRawPath);
                        currentEntry.AddItem(resolvedItem);
                    }

                    continue;
                }

                if (line.StartsWith("ProjectSection(SolutionItems)", StringComparison.OrdinalIgnoreCase))
                {
                    inSolutionItems = true;
                }

                continue;
            }

            if (inNestedProjects)
            {
                if (line.Equals("EndGlobalSection", StringComparison.OrdinalIgnoreCase))
                {
                    inNestedProjects = false;
                    continue;
                }

                var nestedMatch = NestedProjectRegex().Match(line);
                if (nestedMatch.Success)
                {
                    var childId = NormalizeGuid(nestedMatch.Groups[1].Value);
                    var parentId = NormalizeGuid(nestedMatch.Groups[2].Value);
                    nestedProjects[childId] = parentId;
                }

                continue;
            }

            if (line.StartsWith("GlobalSection(NestedProjects)", StringComparison.OrdinalIgnoreCase))
            {
                inNestedProjects = true;
                continue;
            }

            if (line.StartsWith("Project(", StringComparison.OrdinalIgnoreCase))
            {
                var match = ProjectLineRegex().Match(line);
                if (match.Success)
                {
                    var typeId = NormalizeGuid(match.Groups[1].Value);
                    var entryName = match.Groups[2].Value;
                    var entryPath = match.Groups[3].Value;
                    var id = NormalizeGuid(match.Groups[4].Value);
                    currentEntry = new RawSlnEntry(id, entryName, entryPath, typeId);
                    rawEntries.Add(currentEntry);
                }
            }
        }

        var folders = new List<SolutionFolder>();
        var projects = new List<SolutionProject>();

        foreach (var entry in rawEntries)
        {
            nestedProjects.TryGetValue(entry.Id, out var parentId);

            if (string.Equals(entry.TypeId, SolutionFolderTypeId, StringComparison.OrdinalIgnoreCase))
            {
                folders.Add(new SolutionFolder(entry.Id, entry.Name, parentId, entry.Items));
            }
            else
            {
                var relativePath = NormalizeRelativePath(entry.RawPath);
                var fullPath = ResolvePath(solutionDir, entry.RawPath);
                projects.Add(new SolutionProject(entry.Id, entry.Name, relativePath, fullPath, parentId, entry.TypeId));
            }
        }

        return new SolutionDocument(solutionPath, name, folders, projects);
    }

    internal static string GetDirectoryName(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        var end = trimmed.Length;
        while (end > 1 && (trimmed[end - 1] == '/' || trimmed[end - 1] == '\\'))
        {
            // Keep Windows drive root like C:\ or C:/ intact.
            if (end == 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            {
                break;
            }

            end--;
        }

        var span = trimmed[..end];
        var lastSlash = span.LastIndexOfAny(['/', '\\']);
        if (lastSlash < 0)
        {
            return string.Empty;
        }

        if (lastSlash == 0)
        {
            return span[..1];
        }

        if (lastSlash == 2 && char.IsAsciiLetter(span[0]) && span[1] == ':')
        {
            return span[..3];
        }

        return span[..lastSlash];
    }

    internal static string GetFileNameWithoutExtension(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim().TrimEnd('/', '\\');
        var lastSlash = trimmed.LastIndexOfAny(['/', '\\']);
        var fileName = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
        var lastDot = fileName.LastIndexOf('.');
        return lastDot > 0 ? fileName[..lastDot] : fileName;
    }

    internal static string NormalizeRelativePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count > 0 && stack[^1] != "..")
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                else
                {
                    stack.Add("..");
                }

                continue;
            }

            stack.Add(segment);
        }

        return string.Join('/', stack);
    }

    internal static string ResolvePath(string baseDirectory, string relativePath)
    {
        var trimmedRel = relativePath.Trim();
        if (trimmedRel.Length == 0)
        {
            return string.Empty;
        }

        if (IsAbsolutePath(trimmedRel))
        {
            return NormalizeAbsolutePath(trimmedRel, DetectSeparator(trimmedRel));
        }

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return NormalizeRelativePath(trimmedRel);
        }

        var trimmedBase = baseDirectory.Trim();
        var separator = DetectSeparator(trimmedBase);
        var combined = $"{trimmedBase}{separator}{trimmedRel}";

        return IsAbsolutePath(trimmedBase)
            ? NormalizeAbsolutePath(combined, separator)
            : NormalizeRelativePath(combined).Replace('/', separator);
    }

    private static bool IsAbsolutePath(string path)
    {
        if (path.Length == 0)
        {
            return false;
        }

        if (path[0] == '/' || path[0] == '\\')
        {
            return true;
        }

        return path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
    }

    private static char DetectSeparator(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return '\\';
        }

        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        {
            return '\\';
        }

        return path.Contains('\\') && !path.Contains('/') ? '\\' : '/';
    }

    private static string NormalizeAbsolutePath(string path, char separator)
    {
        string root;
        string remainder;

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            var uncParts = path[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (uncParts.Length >= 2)
            {
                root = $"{separator}{separator}{uncParts[0]}{separator}{uncParts[1]}";
                remainder = string.Join('/', uncParts.Skip(2));
            }
            else
            {
                root = $"{separator}{separator}";
                remainder = string.Join('/', uncParts);
            }
        }
        else if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            root = $"{path[..2]}{separator}";
            remainder = path.Length > 2 ? path[2..].TrimStart('/', '\\') : string.Empty;
        }
        else
        {
            root = separator.ToString();
            remainder = path.TrimStart('/', '\\');
        }

        var segments = remainder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                continue;
            }

            stack.Add(segment);
        }

        if (stack.Count == 0)
        {
            return root;
        }

        var joined = string.Join(separator, stack);
        return root.EndsWith(separator)
            ? $"{root}{joined}"
            : $"{root}{separator}{joined}";
    }

    private static string NormalizeGuid(string value)
    {
        return value.Trim().Trim('{', '}').ToUpperInvariant();
    }

    private static string? GetAttributeValue(XElement element, string attributeName)
    {
        foreach (var attr in element.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, attributeName, StringComparison.OrdinalIgnoreCase))
            {
                return attr.Value;
            }
        }

        return null;
    }

    private static string InferProjectTypeId(string relativePath)
    {
        if (relativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return CSharpProjectTypeId;
        }

        if (relativePath.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase))
        {
            return FSharpProjectTypeId;
        }

        if (relativePath.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase))
        {
            return VisualBasicProjectTypeId;
        }

        if (relativePath.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase))
        {
            return CppProjectTypeId;
        }

        return string.Empty;
    }

    [GeneratedRegex(@"^Project\(""\{?([^""}]+)\}?""\)\s*=\s*""([^""]*)""\s*,\s*""([^""]*)""\s*,\s*""\{?([^""}]+)\}?""\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectLineRegex();

    [GeneratedRegex(@"^\{?([^}=\s]+)\}?\s*=\s*\{?([^}=\s]+)\}?\s*$")]
    private static partial Regex NestedProjectRegex();

    private sealed class MutableFolder(string id, string name, string? parentId)
    {
        private readonly HashSet<string> _itemSet = new(StringComparer.OrdinalIgnoreCase);

        public string Id { get; } = id;
        public string Name { get; } = name;
        public string? ParentId { get; } = parentId;
        public List<string> Items { get; } = [];

        public void AddItem(string item)
        {
            if (_itemSet.Add(item))
            {
                Items.Add(item);
            }
        }
    }

    private sealed class RawSlnEntry(string id, string name, string rawPath, string typeId)
    {
        private readonly HashSet<string> _itemSet = new(StringComparer.OrdinalIgnoreCase);

        public string Id { get; } = id;
        public string Name { get; } = name;
        public string RawPath { get; } = rawPath;
        public string TypeId { get; } = typeId;
        public List<string> Items { get; } = [];

        public void AddItem(string item)
        {
            if (_itemSet.Add(item))
            {
                Items.Add(item);
            }
        }
    }
}
