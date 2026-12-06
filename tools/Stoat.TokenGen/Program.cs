using Stoat.TokenGen;

// Usage: Stoat.TokenGen <tokens.json> <output-dir> --assembly <name> --namespace <ns> --folder <avares folder>
//                       [--embed "<Family>=<avares uri>"]...
if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: Stoat.TokenGen <tokens.json> <output-dir> --assembly <name> --namespace <ns> --folder <path> [--embed \"Family=uri\"]...");
    return 2;
}

var input = args[0];
var output = args[1];
string assembly = "Stoat.App", ns = "Stoat.App.Themes", folder = "Themes/Generated";
var embedded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
for (var i = 2; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"Missing value for option '{args[i]}'.");
        return 2;
    }

    switch (args[i])
    {
        case "--assembly": assembly = args[i + 1]; break;
        case "--namespace": ns = args[i + 1]; break;
        case "--folder": folder = args[i + 1].Replace('\\', '/').Trim('/'); break;
        case "--embed":
            var parts = args[i + 1].Split('=', 2);
            if (parts.Length != 2)
            {
                Console.Error.WriteLine($"Invalid --embed value '{args[i + 1]}'.");
                return 2;
            }

            embedded[parts[0].Trim()] = parts[1].Trim();
            break;
        default:
            Console.Error.WriteLine($"Unknown option '{args[i]}'.");
            return 2;
    }
}

if (!File.Exists(input))
{
    Console.Error.WriteLine($"Token file not found: {input}");
    return 1;
}

try
{
    var set = TokenLoader.Load(File.ReadAllText(input), embedded);
    var files = Emitter.Emit(set, new EmitOptions(assembly, ns, folder));
    var outputRoot = Path.GetFullPath(output);
    Directory.CreateDirectory(outputRoot);
    var rootWithSep = outputRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var written = 0;
    foreach (var f in files)
    {
        var path = Path.GetFullPath(Path.Join(outputRoot, f.RelativePath));
        if (!path.StartsWith(rootWithSep, pathComparison))
        {
            throw new InvalidDataException($"Refusing to write outside output directory: '{f.RelativePath}'.");
        }

        // Write only on change so incremental builds and file timestamps stay stable.
        if (!File.Exists(path) || File.ReadAllText(path) != f.Content)
        {
            File.WriteAllText(path, f.Content);
            written++;
        }
    }

    Console.WriteLine($"Stoat.TokenGen: {set.Themes.Count} themes, {set.Colors.Count} colours, {files.Count} files ({written} updated).");
    return 0;
}
catch (Exception ex) when (ex is FormatException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Stoat.TokenGen: error: {ex.Message}");
    return 1;
}
