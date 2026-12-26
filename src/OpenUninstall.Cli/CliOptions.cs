namespace OpenUninstall.Cli;

internal sealed record CliOptions
{
    public required string Command { get; init; }
    public string? Target { get; init; }
    public string? Id { get; init; }
    public string? Search { get; init; }
    public string? InFile { get; init; }
    public IReadOnlyList<string> Selections { get; init; } = [];
    public bool Json { get; init; }
    public bool Verbose { get; init; }
    public bool Apply { get; init; }
    public bool AllowReal { get; init; }
    public bool Silent { get; init; }
    public bool ForceCritical { get; init; }

    public static CliOptions Parse(string[] args)
    {
        if (args.Length == 0)
            throw new ArgumentException("缺少命令");

        var command = args[0].ToLowerInvariant();
        string[] valid = command switch
        {
            "list" => ["--search", "--verbose"],
            "uninstall" => ["--target", "--id", "--apply", "--allow-real", "--silent", "--interactive", "--force-critical"],
            "residue" => ["--target"],
            "clean" => ["--target", "--select", "--apply", "--allow-real"],
            "restore" => ["--in", "--apply", "--allow-real"],
            "version" or "history" or "help" or "--help" or "-h" => [],
            _ => throw new ArgumentException("未知命令")
        };

        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        var selections = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (key is not ("--json" or "--help" or "-h") && !valid.Contains(key))
                throw new ArgumentException($"未知或不适用于该命令的参数（第 {i + 1} 项）");
            if (options.ContainsKey(key))
                throw new ArgumentException($"参数重复 {key}");

            string? value = null;
            if (key is "--target" or "--id" or "--search" or "--in" or "--select")
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].TrimStart().StartsWith('-')
                    || args[i].Any(char.IsControl))
                    throw new ArgumentException($"{key} 缺少有效值");
                value = args[i];
                if (key == "--select")
                {
                    if (!IsExactPath(value))
                        throw new ArgumentException("--select 需要扫描结果中的完整路径，不能含通配符或相对路径");
                    selections.Add(value);
                    continue;
                }
            }
            options.Add(key, value);
        }

        if (options.ContainsKey("--help") || options.ContainsKey("-h") || command is "--help" or "-h")
            command = "help";
        if (options.ContainsKey("--silent") && options.ContainsKey("--interactive"))
            throw new ArgumentException("--silent 和 --interactive 不能同时使用");
        if (command == "uninstall" && !options.ContainsKey("--target") && !options.ContainsKey("--id"))
            throw new ArgumentException("缺少 --target 或 --id");
        if (command is "residue" or "clean" && !options.ContainsKey("--target"))
            throw new ArgumentException("缺少 --target");
        if (command == "restore" && !options.ContainsKey("--in"))
            throw new ArgumentException("缺少 --in");

        return new CliOptions
        {
            Command = command,
            Target = options.GetValueOrDefault("--target"),
            Id = options.GetValueOrDefault("--id"),
            Search = options.GetValueOrDefault("--search"),
            InFile = options.GetValueOrDefault("--in"),
            Selections = selections,
            Json = options.ContainsKey("--json"),
            Verbose = options.ContainsKey("--verbose"),
            Apply = options.ContainsKey("--apply"),
            AllowReal = options.ContainsKey("--allow-real"),
            Silent = !options.ContainsKey("--interactive"),
            ForceCritical = options.ContainsKey("--force-critical")
        };
    }

    private static bool IsExactPath(string value)
    {
        if (value.IndexOfAny(['*', '?', '/', '"']) >= 0 || value.Split('\\').Any(p => p is "" or "." or ".."))
            return false;
        if (value.Length > 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\')
            return value.IndexOf(':', 2) < 0;
        var separator = value.IndexOf('\\');
        return separator > 0 && value[..separator].ToUpperInvariant() is
            "HKEY_CURRENT_USER" or "HKEY_LOCAL_MACHINE" or "HKEY_CLASSES_ROOT" or "HKEY_USERS"
            or "HKEY_CURRENT_CONFIG" or "HKCU" or "HKLM" or "HKCR" or "HKU" or "HKCC";
    }
}
