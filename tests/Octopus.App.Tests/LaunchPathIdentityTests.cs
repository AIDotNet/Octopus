using Octopus.App.Services;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LaunchPathIdentityTests
{
    [Fact]
    public void Trailing_space_is_literal_and_trailing_dot_is_normalized_on_windows()
    {
        var directory = Directory.CreateTempSubdirectory("octopus-path-identity-").FullName;
        try
        {
            // .NET's Windows file APIs preserve a trailing space as a literal name; trailing dots still normalize.
            Assert.False(LaunchPathIdentity.Same(directory + " ", directory, directory));
            Assert.Equal(OperatingSystem.IsWindows(), LaunchPathIdentity.Same(directory + ".", directory, directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Windows_extended_paths_keep_literal_segments()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var directory = Directory.CreateTempSubdirectory("octopus-path-extended-").FullName;
        try
        {
            var extendedDirectory = @"\\?\" + directory;
            var extendedSpaced = extendedDirectory + " ";
            // \\?\ opts out of Win32 trailing-space/dot trimming, so the two names are distinct even when the
            // filesystem cannot create the trailing-space name.
            Assert.False(LaunchPathIdentity.Same(extendedSpaced, extendedDirectory, directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Windows_drive_relative_values_use_the_child_current_directory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var parent = Directory.CreateTempSubdirectory("octopus-path-parent-").FullName;
        var child = Directory.CreateTempSubdirectory("octopus-path-child-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(parent, "relative"));
            Directory.CreateDirectory(Path.Combine(child, "relative"));
            var drive = Path.GetPathRoot(child)![..2];
            var value = drive + "relative";
            var expected = Path.Combine(child, "relative");
            Assert.Equal(expected, LaunchPathIdentity.Resolve(value, child));
            Assert.True(LaunchPathIdentity.Same(value, expected, child));
            Assert.False(LaunchPathIdentity.Same(value, Path.Combine(parent, "relative"), child));

            // The child's per-drive current directory on a different drive is not observable here; refuse identity.
            var otherDrive = string.Equals(drive, "Z:", StringComparison.OrdinalIgnoreCase) ? "Y:" : "Z:";
            Assert.False(LaunchPathIdentity.Same(otherDrive + "relative", expected, child));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
            Directory.Delete(child, recursive: true);
        }
    }

    [Fact]
    public void Windows_root_relative_values_use_one_drive_separator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        Assert.Equal(@"D:\accounts\work", LaunchPathIdentity.Resolve(@"\accounts\work", @"D:\workspace"));
        Assert.Equal(@"D:\accounts\work", LaunchPathIdentity.Resolve(@"/accounts/work", @"D:\workspace"));
        Assert.True(LaunchPathIdentity.Same(@"\accounts\work", @"D:\accounts\work", @"D:\workspace"));
        Assert.True(LaunchPathIdentity.Same(@"/accounts/work", @"D:\accounts\work", @"D:\workspace"));
    }

    [Fact]
    public void TryDrive_returns_the_drive_without_a_separator()
    {
        // Assert against the actual helper: it returns "D:", so the root construction must add exactly one separator.
        var method = typeof(LaunchPathIdentity).GetMethod(
            "TryDrive",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        object[] arguments = [@"D:\child", ""];
        Assert.True((bool)method.Invoke(null, arguments)!);
        Assert.Equal("D:", arguments[1]);
    }

    [Fact]
    public void Raw_child_markers_match_the_resolved_identity()
    {
        var root = Directory.CreateTempSubdirectory("octopus-path-oracle-").FullName;
        var parent = Directory.CreateDirectory(Path.Combine(root, "parent")).FullName;
        var childOne = Directory.CreateDirectory(Path.Combine(root, "child-one")).FullName;
        var childTwo = Directory.CreateDirectory(Path.Combine(root, "child-two")).FullName;
        try
        {
            string Marker(string directory, string name)
            {
                var path = Directory.CreateDirectory(directory).FullName;
                File.WriteAllText(Path.Combine(path, "marker"), name);
                return path;
            }

            Marker(Path.Combine(parent, "relative"), "parent-relative");
            Marker(Path.Combine(childOne, "relative"), "child-one-relative");
            Marker(Path.Combine(childTwo, "relative"), "child-two-relative");
            foreach (var (child, label) in new[] { (childOne, "child-one"), (childTwo, "child-two") })
            {
                Marker(Path.Combine(child, "nominal"), label + "-nominal");
            }

            var inputs = new List<string> { "relative", Path.Combine(childOne, "relative") };
            if (!OperatingSystem.IsWindows())
            {
                foreach (var (child, label) in new[] { (childOne, "child-one"), (childTwo, "child-two") })
                {
                    Marker(Path.Combine(child, "nominal "), label + "-spaced");
                    Marker(Path.Combine(child, "nominal."), label + "-dotted");
                }
                inputs.Add("nominal ");
                inputs.Add("nominal.");
            }

            var drive = "";
            if (OperatingSystem.IsWindows())
            {
                drive = Path.GetPathRoot(childOne)![..2];
                inputs.Add(drive + "relative");

                // Both separator spellings of a drive-root-relative value resolve under the child's current drive,
                // not the parent cwd.
                inputs.Add(childOne[2..] + "\\relative");
                inputs.Add(childOne[2..].Replace('\\', '/') + "/relative");

                // Ordinary NTFS spelling normalizes trailing dots, while a trailing space is a literal name that only
                // an extended-length path can create. Give each child adjacent literal-space and literal-dot markers.
                foreach (var (child, label) in new[] { (childOne, "child-one"), (childTwo, "child-two") })
                {
                    Marker(@"\\?\" + Path.Combine(child, "nominal "), label + "-literal-space");
                    Marker(@"\\?\" + Path.Combine(child, "nominal."), label + "-literal-dot");
                }
                inputs.Add("nominal ");
                inputs.Add("nominal.");
                inputs.Add(Path.Combine(childOne, "nominal "));
                inputs.Add(Path.Combine(childOne, "nominal."));

                // Extended-length names opt out; distinct markers prove they stay literal.
                var extended = @"\\?\" + Path.Combine(childOne, "extended");
                var extendedSpaced = extended + " ";
                var extendedDotted = extended + ".";
                Directory.CreateDirectory(extendedSpaced);
                Directory.CreateDirectory(extendedDotted);
                File.WriteAllText(extendedSpaced + "\\marker", "extended-space");
                File.WriteAllText(extendedDotted + "\\marker", "extended-dot");
                inputs.Add(extendedSpaced);
                inputs.Add(extendedDotted);
            }

            // The parent's current directory used to leak into drive-relative resolution. Predict with the parent
            // cwd deliberately different, then restore before running the raw children.
            var previous = Environment.CurrentDirectory;
            var predictions = new Dictionary<(string Child, string Input), string>();
            try
            {
                Environment.CurrentDirectory = parent;
                foreach (var child in new[] { childOne, childTwo })
                {
                    foreach (var input in inputs)
                    {
                        predictions[(child, input)] = LaunchPathIdentity.Resolve(input, child);
                    }
                }
            }
            finally
            {
                Environment.CurrentDirectory = previous;
            }

            var script = OperatingSystem.IsWindows() ? "" : WriteProbe(root);
            foreach (var child in new[] { childOne, childTwo })
            {
                foreach (var input in inputs)
                {
                    var expected = predictions[(child, input)];
                    var expectedMarker = File.ReadAllText(Path.Combine(expected, "marker"));
                    var actual = RunProbe(script, child, input, OperatingSystem.IsWindows());
                    Assert.Equal(expectedMarker, actual.Marker);
                    Assert.True(
                        LaunchPathIdentity.Same(input, actual.EffectiveDirectory, child),
                        $"Expected Same({input}, {actual.EffectiveDirectory}, {child}) to be true");
                }

                // Explicit inequality for truly distinct nominal vs literal space, plus positive controls.
                var childNominal = Path.Combine(child, "nominal");
                Assert.False(LaunchPathIdentity.Same("nominal ", childNominal, child));
                Assert.False(LaunchPathIdentity.Same(childNominal + " ", childNominal, child));
                Assert.True(LaunchPathIdentity.Same("nominal ", childNominal + " ", child));
                Assert.Equal(OperatingSystem.IsWindows(), LaunchPathIdentity.Same("nominal.", childNominal, child));
            }

            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    Path.Combine(childOne, "relative"),
                    predictions[(childOne, drive + "relative")]);
                Assert.Equal(
                    Path.Combine(childTwo, "relative"),
                    predictions[(childTwo, drive + "relative")]);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string WriteProbe(string root)
    {
        var shell = Path.Combine(root, "probe.sh");
        File.WriteAllText(
            shell,
            "#!/bin/sh\n/bin/cat \"$1\"\nprintf '\\n'\nd=$(dirname -- \"$1\")\n(cd -- \"$d\" && printf '%s' \"$PWD\")\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return shell;
    }

    private static (string Marker, string EffectiveDirectory) RunProbe(string script, string workingDirectory, string input, bool windows)
    {
        var separator = windows ? "\\" : "/";
        var psi = new System.Diagnostics.ProcessStartInfo(windows ? "powershell.exe" : "/bin/sh")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (windows)
        {
            // PowerShell's .NET file API accepts extended (\\?\) paths, unlike cmd's type.
            // Measure both the raw-read marker and the containing directory of the full joined marker path.
            psi.Environment["OCTOPUS_PATH_ORACLE_MARKER"] = input + separator + "marker";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "[Console]::Out.WriteLine([IO.File]::ReadAllText($env:OCTOPUS_PATH_ORACLE_MARKER)); " +
                "[Console]::Out.Write([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($env:OCTOPUS_PATH_ORACLE_MARKER)))");
        }
        else
        {
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add(input + separator + "marker");
        }
        using var process = System.Diagnostics.Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"probe failed: {stderr.Result}");
        var lines = stdout.Result.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        Assert.True(lines.Length >= 2, $"probe output missing effective directory: {stdout.Result}");
        return (lines[0].Trim(), lines[1]);
    }

    [Fact]
    public void Relative_values_use_the_child_working_directory_and_follow_links()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var root = Directory.CreateTempSubdirectory("octopus-path-links-").FullName;
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            Directory.CreateDirectory(Path.Combine(real, "child"));
            Directory.CreateSymbolicLink(Path.Combine(root, "moved"), real);
            Assert.True(LaunchPathIdentity.Same("moved/child", "real/child", root));
            Assert.False(LaunchPathIdentity.Same("moved/child", "real", root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
