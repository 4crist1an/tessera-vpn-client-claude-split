namespace ClaudeSplit;

internal sealed record ZapretSettings(int GameMode, string Tcp, string Udp, int IpSet)
{
    private static readonly string[] GameModes = ["disabled", "all", "tcp", "udp"];
    private const string DefaultRange = "1024-65535";
    private const string DisabledIpSet = "203.0.113.113/32";

    private static string GameFile(string root) => Path.Combine(root, "utils", "game_filter.enabled");
    private static string IpSetFile(string root) => Path.Combine(root, "lists", "ipset-all.txt");

    public static bool Supported(string root) =>
        ZapretRelease.Core(root) == "winws2" && File.Exists(Path.Combine(root, "service.bat"));

    public static ZapretSettings Load(string root)
    {
        int mode = 0;
        string tcp = DefaultRange, udp = DefaultRange;
        var path = GameFile(root);
        if (File.Exists(path)) {
            foreach (var line in File.ReadLines(path)) {
                var parts = line.Trim().ToLowerInvariant().Split('=', 2);
                switch (parts[0]) {
                    case "mode" when parts.Length == 2: mode = Array.IndexOf(GameModes, parts[1]); break;
                    case "all" when parts.Length == 1: mode = 1; break;
                    case "tcp" when parts.Length == 1: mode = 2; break;
                    case "udp" when parts.Length == 1: mode = 3; break;
                    case "tcp": tcp = parts[1]; break;
                    case "udp": udp = parts[1]; break;
                }
            }
        }
        return new(Math.Max(0, mode), tcp, udp, ReadIpSet(root));
    }

    public void Save(string root)
    {
        if (!Supported(root)) throw new IOException("Эти настройки требуют Flowseal с ядром winws2.");
        var tcp = ValidatePorts(Tcp, "TCP");
        var udp = ValidatePorts(Udp, "UDP");
        WriteIpSet(root, IpSet);
        Profile.Write(GameFile(root), $"mode={GameModes[GameMode]}\r\ntcp={tcp}\r\nudp={udp}\r\n");
    }

    public static void Preserve(string oldRoot, string newRoot)
    {
        if (!Supported(oldRoot) || !Supported(newRoot)) return;
        if (File.Exists(GameFile(oldRoot)))
            File.Copy(GameFile(oldRoot), GameFile(newRoot), true);
        if (File.Exists(IpSetFile(oldRoot)))
            WriteIpSet(newRoot, ReadIpSet(oldRoot));
    }

    private static int ReadIpSet(string root)
    {
        var path = IpSetFile(root);
        if (!File.Exists(path)) return 0;
        var contents = File.ReadAllText(path).Trim();
        return contents.Length == 0 ? 2 : contents == DisabledIpSet ? 1 : 0;
    }

    private static void WriteIpSet(string root, int requested)
    {
        int current = ReadIpSet(root);
        if (requested == current) return;
        var path = IpSetFile(root);
        var backup = path + ".backup";
        if (requested == 0) {
            if (!File.Exists(backup)) throw new IOException("Нет сохранённого списка IPSet. Обнови пакет Flowseal.");
            File.Move(backup, path, true);
            return;
        }
        if (current == 0) File.Copy(path, backup, true);
        Profile.Write(path, requested == 1 ? DisabledIpSet + "\r\n" : "");
    }

    private static string ValidatePorts(string value, string protocol)
    {
        value = value.Replace(" ", "");
        foreach (var item in value.Split(',')) {
            var ports = item.Split('-');
            static bool Port(string part, out int number) =>
                int.TryParse(part, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out number)
                && number is >= 1 and <= 65535 && part[0] != '0';
            if (ports.Length > 2 || !Port(ports[0], out int start)
                || (ports.Length == 2 && (!Port(ports[1], out int end) || end < start)))
                throw new IOException($"Проверь порты {protocol}. Пример: 3074,5000-5100.");
        }
        return value;
    }
}
