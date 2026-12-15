using System.Xml.Linq;

namespace Octopus.FileSystem.Solutions;

public static class MsBuildProjectParser
{
    public const string DirectoryPackagesPropsFileName = "Directory.Packages.props";

    public static MsBuildProjectInfo Parse(
        string projectPath,
        string projectXml,
        IReadOnlyDictionary<string, string>? centralPackageVersions = null)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        ArgumentNullException.ThrowIfNull(projectXml);

        var name = SolutionParser.GetFileNameWithoutExtension(projectPath);
        var cleanedXml = projectXml.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(cleanedXml))
        {
            return new MsBuildProjectInfo(projectPath, name, null, [], [], [], IsExecutable: false);
        }

        var projectDir = SolutionParser.GetDirectoryName(projectPath);
        var doc = XDocument.Parse(cleanedXml);
        var root = doc.Root;
        if (root is null)
        {
            return new MsBuildProjectInfo(projectPath, name, null, [], [], [], IsExecutable: false);
        }

        string? outputType = null;
        var targetFrameworks = new List<string>();
        var seenFrameworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packagesById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var packages = new List<MsBuildPackageReference>();
        var projectReferences = new List<string>();
        var seenProjectRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IReadOnlyDictionary<string, string>? caseInsensitiveCentral = null;
        if (centralPackageVersions is not null)
        {
            caseInsensitiveCentral = ToCaseInsensitiveLookup(centralPackageVersions);
        }

        foreach (var group in root.Elements())
        {
            var groupName = group.Name.LocalName;
            if (string.Equals(groupName, "PropertyGroup", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var prop in group.Elements())
                {
                    var propName = prop.Name.LocalName;
                    if (string.Equals(propName, "OutputType", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = prop.Value.Trim();
                        if (!string.IsNullOrEmpty(val) && outputType is null)
                        {
                            outputType = val;
                        }
                    }
                    else if (string.Equals(propName, "TargetFramework", StringComparison.OrdinalIgnoreCase))
                    {
                        AddTargetFramework(prop.Value, targetFrameworks, seenFrameworks);
                    }
                    else if (string.Equals(propName, "TargetFrameworks", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var tfm in prop.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            AddTargetFramework(tfm, targetFrameworks, seenFrameworks);
                        }
                    }
                }
            }
            else if (string.Equals(groupName, "ItemGroup", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var item in group.Elements())
                {
                    var itemName = item.Name.LocalName;
                    if (string.Equals(itemName, "PackageReference", StringComparison.OrdinalIgnoreCase))
                    {
                        var include = GetAttributeValue(item, "Include");
                        if (!string.IsNullOrWhiteSpace(include))
                        {
                            var packageId = include.Trim();
                            var explicitVersion = ReadPackageVersion(item);

                            string? resolvedVersion;
                            bool isCentrallyManaged;
                            if (!string.IsNullOrWhiteSpace(explicitVersion))
                            {
                                resolvedVersion = explicitVersion;
                                isCentrallyManaged = false;
                            }
                            else if (caseInsensitiveCentral is not null
                                && caseInsensitiveCentral.TryGetValue(packageId, out var centralVersion))
                            {
                                resolvedVersion = centralVersion;
                                isCentrallyManaged = true;
                            }
                            else
                            {
                                resolvedVersion = null;
                                isCentrallyManaged = false;
                            }

                            var packageRef = new MsBuildPackageReference(packageId, resolvedVersion, isCentrallyManaged);
                            if (packagesById.TryGetValue(packageId, out var existingIndex))
                            {
                                packages[existingIndex] = packageRef;
                            }
                            else
                            {
                                packagesById[packageId] = packages.Count;
                                packages.Add(packageRef);
                            }
                        }
                        else
                        {
                            var update = GetAttributeValue(item, "Update");
                            var updatedVersion = ReadPackageVersion(item);
                            if (!string.IsNullOrWhiteSpace(update)
                                && !string.IsNullOrWhiteSpace(updatedVersion)
                                && packagesById.TryGetValue(update.Trim(), out var existingIndex))
                            {
                                var existing = packages[existingIndex];
                                packages[existingIndex] = existing with { Version = updatedVersion, IsCentrallyManaged = false };
                            }
                        }
                    }
                    else if (string.Equals(itemName, "ProjectReference", StringComparison.OrdinalIgnoreCase))
                    {
                        var include = GetAttributeValue(item, "Include");
                        if (!string.IsNullOrWhiteSpace(include))
                        {
                            var resolvedRef = SolutionParser.ResolvePath(projectDir, include);
                            if (seenProjectRefs.Add(resolvedRef))
                            {
                                projectReferences.Add(resolvedRef);
                            }
                        }
                    }
                }
            }
        }

        var isExecutable = string.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outputType, "WinExe", StringComparison.OrdinalIgnoreCase);

        return new MsBuildProjectInfo(
            projectPath,
            name,
            outputType,
            targetFrameworks,
            packages,
            projectReferences,
            isExecutable);
    }

    public static IReadOnlyDictionary<string, string> ParseDirectoryPackagesProps(string propsXml)
    {
        ArgumentNullException.ThrowIfNull(propsXml);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cleanedXml = propsXml.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(cleanedXml))
        {
            return result;
        }

        var doc = XDocument.Parse(cleanedXml);
        var root = doc.Root;
        if (root is null)
        {
            return result;
        }

        foreach (var group in root.Elements())
        {
            if (!string.Equals(group.Name.LocalName, "ItemGroup", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var item in group.Elements())
            {
                if (!string.Equals(item.Name.LocalName, "PackageVersion", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var id = GetAttributeValue(item, "Include") ?? GetAttributeValue(item, "Update");
                var version = ReadPackageVersion(item);
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(version))
                {
                    result[id.Trim()] = version;
                }
            }
        }

        return result;
    }

    public static string? FindNearestDirectoryPackagesProps(string startDir)
    {
        if (string.IsNullOrWhiteSpace(startDir))
        {
            return null;
        }

        var current = File.Exists(startDir) ? Path.GetDirectoryName(startDir) : startDir;
        if (string.IsNullOrWhiteSpace(current))
        {
            return null;
        }

        DirectoryInfo? dir;
        try
        {
            dir = new DirectoryInfo(current);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }

        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, DirectoryPackagesPropsFileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static void AddTargetFramework(string rawValue, List<string> targetFrameworks, HashSet<string> seen)
    {
        var trimmed = rawValue.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        if (trimmed.StartsWith("$(", StringComparison.Ordinal) && trimmed.EndsWith(')'))
        {
            return;
        }

        if (seen.Add(trimmed))
        {
            targetFrameworks.Add(trimmed);
        }
    }

    private static string? ReadPackageVersion(XElement element)
    {
        var version = GetAttributeValue(element, "VersionOverride")
            ?? GetAttributeValue(element, "Version")
            ?? GetChildElementValue(element, "VersionOverride")
            ?? GetChildElementValue(element, "Version");

        return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
    }

    private static string? GetAttributeValue(XElement element, string name)
    {
        foreach (var attr in element.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
            {
                return attr.Value;
            }
        }

        return null;
    }

    private static string? GetChildElementValue(XElement element, string name)
    {
        foreach (var child in element.Elements())
        {
            if (string.Equals(child.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
            {
                return child.Value;
            }
        }

        return null;
    }

    private static Dictionary<string, string> ToCaseInsensitiveLookup(IReadOnlyDictionary<string, string> source)
    {
        if (source is Dictionary<string, string> dict && Equals(dict.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return dict;
        }

        var copy = new Dictionary<string, string>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            copy[key] = value;
        }

        return copy;
    }
}
