using System.ComponentModel;

namespace ClaudeSplit;

public sealed class ConnectionRow(string name, Node? node = null, Subscription? subscription = null,
    IReadOnlyList<ConnectionRow>? children = null) : INotifyPropertyChanged
{
    public string Name { get; } = name;
    public Node? Node { get; } = node;
    public Subscription? Subscription { get; } = subscription;
    public IReadOnlyList<ConnectionRow>? Children { get; } = children;
    public bool IsGroup => Children != null;
    public bool IsNode => Node != null;
    public string Detail => Node is { } item ? item.XrayConfigPath is null ? new Uri(item.Address).Scheme.ToUpperInvariant() : "XRAY"
        : Children is { } rows ? $"{rows.Count}" : "";

    public event PropertyChangedEventHandler? PropertyChanged;
    private string latency="—";
    public string Latency {
        get => latency;
        set {
            if (latency == value) return;
            latency = value;
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Latency)));
        }
    }
}
