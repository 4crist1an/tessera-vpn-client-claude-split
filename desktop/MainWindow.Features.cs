using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using System.IO.Compression;
using System.Text.Json;

namespace ClaudeSplit;

public partial class MainWindow
{
    private Catalog catalog = new([],[]);
    private bool busy;
    private static string MotionFile => Path.Combine(Profile.Folder,"reduce-motion");

    private void InitFeatures() {
        NodesStatus.PropertyChanged += (_, change) => {
            if (change.Property == TextBlock.TextProperty)
                NodesStatus.IsVisible = !string.IsNullOrWhiteSpace(NodesStatus.Text);
        };
        try { catalog=Catalog.Load(); } catch (Exception) { NodesStatus.Text="Не удалось открыть локальный каталог."; }
        Tiles.Attach(this);
        SelectPage(0);
        SelectSettings(SettingsNetwork,new RoutedEventArgs());
        InitAppearance();
        KeyDown+=(_,e)=>{
            if(e.Key==Avalonia.Input.Key.F5) InspectGuard(null,new RoutedEventArgs());
            if(e.KeyModifiers==(Avalonia.Input.KeyModifiers.Control|Avalonia.Input.KeyModifiers.Shift)
                &&e.Key==Avalonia.Input.Key.V&&Toggle.IsVisible) ToggleClick(null,new RoutedEventArgs());
            if(e.KeyModifiers==Avalonia.Input.KeyModifiers.Control && e.Key is >= Avalonia.Input.Key.D1 and <= Avalonia.Input.Key.D4) {
                SelectPage(e.Key switch {
                    Avalonia.Input.Key.D1=>0,Avalonia.Input.Key.D2=>3,Avalonia.Input.Key.D3=>4,_=>2
                });
                e.Handled=true;
            }
        };
        ReduceMotion.IsChecked=File.Exists(MotionFile);
        UnloadInTray.IsChecked=File.Exists(UnloadWindowFile);
        Tiles.SetAnimation(ReduceMotion.IsChecked!=true);
        StatusGlyph.SetAnimation(ReduceMotion.IsChecked != true);
        MediaMode.IsChecked=saved.MediaThroughVpn;
        CliProxy.IsChecked=saved.CliProxy;
        SendDeviceId.IsChecked = !saved.OmitSubscriptionDeviceId;
        MediaMode.IsCheckedChanged+=(_,_)=>UpdateDraft();
        CliProxy.IsCheckedChanged+=(_,_)=>UpdateDraft();
        SendDeviceId.IsCheckedChanged += (_, _) => UpdateDraft();
        ReloadNodes();
        ReloadZapret();
        Wizard.IsVisible=!Installer.Registered && !File.Exists(Path.Combine(Profile.Folder,"wizard-complete"));
    }
    private readonly Dictionary<string,string> latencies = new(StringComparer.Ordinal);
    private ConnectionRow[] connectionRows = [];
    private IEnumerable<ConnectionRow> ServerRows => connectionRows.SelectMany(group => group.Children ?? []);

    private void ReloadNodes() {
        var selected=NodeList.SelectedItem as ConnectionRow;
        ConnectionRow Row(Node node) {
            var row=new ConnectionRow(node.Name,node);
            if (latencies.TryGetValue(node.XrayConfigPath ?? node.Address,out var ping)) row.Latency=ping;
            else if (node.XrayConfigPath is not null) row.Latency = "—";
            else if (new Uri(node.Address).IsLoopback) row.Latency = "Локальный";
            return row;
        }
        var groups=new List<ConnectionRow>();
        foreach(var sub in catalog.Subscriptions) {
            var rows=catalog.Nodes.Where(n=>n.Group==sub.Name && !Catalog.IsNotice(n.Name)).Select(Row).ToArray();
            groups.Add(new ConnectionRow(sub.Name,subscription:sub,children:rows));
        }
        var manual=catalog.Nodes.Where(n=>catalog.Subscriptions.All(s=>s.Name!=n.Group) && !Catalog.IsNotice(n.Name))
            .DistinctBy(n=>n.Address).ToArray();
        foreach(var group in manual.GroupBy(n=>n.Group!="Вручную" && new Uri(n.Address).Scheme=="vless" ? "Перенесённые серверы" : new Uri(n.Address).Scheme=="vless" ? "Ручные VLESS" : "Прокси"))
            groups.Add(new ConnectionRow(group.Key,children:group.Select(Row).ToArray()));
        connectionRows=groups.ToArray();
        NodeList.ItemsSource=connectionRows;
        NodeList.SelectedItem=selected?.Subscription is { } subSelected
            ? connectionRows.FirstOrDefault(row=>row.Subscription==subSelected)
            : selected?.Node is { XrayConfigPath: not null } previous
                ? ServerRows.FirstOrDefault(row => row.Node?.Group == previous.Group && row.Node?.Name == previous.Name)
                : saved.Engine == "xray" && selected?.Node is null
                    ? ServerRows.FirstOrDefault(row => row.Node?.XrayConfigPath == saved.EngineConfig && row.Node?.XrayConfigPath is not null)
                    : ServerRows.FirstOrDefault(row => row.Node?.XrayConfigPath is null && row.Node?.Address == (selected?.Node?.Address ?? saved.Server));
        ConnectionSelection(null,null);
    }

    private void ConnectionSelection(object? sender, SelectionChangedEventArgs? e) {
        var row=NodeList.SelectedItem as ConnectionRow;
        var selectedNode = row?.Node;
        ChooseNode.IsVisible = selectedNode is not null;
        ChooseNode.IsEnabled = selectedNode is not null && !IsCurrentNode(selectedNode);
        ChooseNodeLabel.Text = selectedNode is null ? "Выбрать" : $"Выбрать «{selectedNode.Name}»";
        ToolTip.SetTip(ChooseNode, ChooseNodeLabel.Text);
        RemoveNode.IsVisible=row?.Node is { } node && catalog.Subscriptions.All(s=>s.Name!=node.Group);
        RefreshSub.IsVisible=RemoveSub.IsVisible=row?.Subscription!=null;
    }

    private void ToggleConnectionGroup(object? sender, RoutedEventArgs e) {
        if(sender is not Button { DataContext: ConnectionRow { IsGroup:true } row } button ||
           button.FindAncestorOfType<TreeViewItem>() is not { } item) return;
        NodeList.SelectedItem=row;
        item.IsExpanded=!item.IsExpanded;
        e.Handled=true;
    }
    private Button[] NavButtons => [NavVpn,NavDomains,NavSettings,NavGuard,NavZapret,NavApps,NavCheck];
    private void Navigate(object? sender,RoutedEventArgs e) {
        if(sender is Button button) SelectPage(Array.IndexOf(NavButtons,button));
    }
    private void SelectPage(int index) {
        if(index<0) return;
        Control[] pages=[PageVpn,PageDomains,PageSettings,PageGuard,ZapretTab,PageApps,PageCheck];
        for(int i=0;i<pages.Length;i++) pages[i].IsVisible=i==index && (pages[i]!=ZapretTab || OperatingSystem.IsWindows());
        var buttons=NavButtons;
        for(int i=0;i<buttons.Length;i++) MarkSelected(buttons[i],i==index);
    }

    private void SelectSettings(object? sender,RoutedEventArgs e) {
        Button[] buttons=[SettingsNetwork,SettingsAppearance,SettingsData];
        Border[] pages=[SettingsNetworkPage,SettingsAppearancePage,SettingsDataPage];
        for(int i=0;i<buttons.Length;i++) {
            bool selected=buttons[i]==sender;
            MarkSelected(buttons[i],selected);
            pages[i].IsVisible=selected;
        }
    }
    private static void MarkSelected(Button button,bool selected) {
        button.Classes.Set("selected",selected);
        Avalonia.Automation.AutomationProperties.SetItemStatus(button,selected?"Выбрано":"");
    }
    private async Task WithNodes(Func<Task> action) {
        if(busy) return;
        busy=true;
        NodesStatus.Text="Выполняется…";
        try { await action(); }
        catch(HttpRequestException) { NodesStatus.Text="Не удалось получить ответ от сервера подписки."; }
        catch(TaskCanceledException) { NodesStatus.Text="Истекло время ожидания."; }
        catch(FormatException e) { NodesStatus.Text=e.Message; }
        catch(Exception) { NodesStatus.Text="Операция не завершена. Проверьте адрес и доступ к файлам приложения."; }
        finally { busy=false; }
    }
    private async void AddConnection(object? sender,RoutedEventArgs e) => await WithNodes(async ()=>{
        var address=ConnectionInput.Text?.Trim()??"";
        if(!Uri.TryCreate(address,UriKind.Absolute,out var uri)) throw new FormatException("Введите полную ссылку.");
        if(ConnectionType.SelectedIndex==0) {
            if (uri.Scheme == "happ" || Uri.UnescapeDataString(address).Contains("happ://crypt", StringComparison.OrdinalIgnoreCase))
                throw new FormatException("Для этой подписки нужен обычный HTTPS URL от провайдера или экспортированный конфиг Xray.");
            if(uri.Scheme is not ("https" or "http")) throw new FormatException("Для подписки нужна ссылка HTTP или HTTPS.");
            var sub=new Subscription(catalog.UniqueName(ConnectionName.Text?.Trim() is {Length:>0} n ? n : uri.Host),address);
            var nodes=await Catalog.Fetch(sub, saved);
            catalog.Subscriptions.Add(sub);
            catalog.Nodes.AddRange(nodes);
            NodesStatus.Text=$"{nodes.Length} узлов добавлено.";
        } else {
            if(ConnectionType.SelectedIndex==1 ? uri.Scheme is not ("http" or "socks5") : uri.Scheme!="vless")
                throw new FormatException("Ссылка не соответствует выбранному типу.");
            catalog.Nodes.Add(Catalog.Parse(address,"Вручную",ConnectionName.Text?.Trim()));
            NodesStatus.Text="Сервер добавлен.";
        }
        catalog.Save();
        ConnectionInput.Text="";
        ConnectionName.Text="";
        ReloadNodes();
    });
    private async void UseNode(object? sender, RoutedEventArgs e) {
        if (NodeList.SelectedItem is ConnectionRow { Node: { } node })
            await WithNodes(() => SelectNode(node));
    }

    private Task SelectNode(Node node) {
        if (profileLoadError is not null || IsCurrentNode(node)) return Task.CompletedTask;
        var candidate = node.XrayConfigPath is null
            ? saved with { Engine = "sing-box", Server = node.Address }
            : PrepareXrayConfig(saved with { Engine = "xray", EngineConfig = node.XrayConfigPath });
        if (Save(candidate, false)) {
            xrayConfigNeedsImport = false;
            LoadEngineOptions();
            UpdateDraft();
            NodesStatus.Text = $"Выбран {node.Name}.";
        }
        return Task.CompletedTask;
    }

    private void OpenNodeMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: ConnectionRow { Node: { } node } row } anchor)
            return;

        NodeList.SelectedItem = row;
        var check = new MenuItem { Header = "Проверить этот узел", IsEnabled = !busy };
        var choose = new MenuItem {
            Header = "Выбрать", IsEnabled = !busy && profileLoadError is null && !IsCurrentNode(node)
        };
        check.Click += async (_, _) => await WithNodes(async () => {
            row.Latency = "Проверяю…";
            string result = await CheckNodeLatency(row, CancellationToken.None);
            NodesStatus.Text = $"{node.Name} · {result}";
        });
        choose.Click += async (_, _) => await WithNodes(() => SelectNode(node));
        var menu = new ContextMenu {
            Placement = e.TryGetPosition(anchor, out _) ? PlacementMode.Pointer : PlacementMode.Bottom,
            CornerRadius = new Avalonia.CornerRadius(10),
            Background = (Avalonia.Media.IBrush)Resources["TesseraDialogBackground"]!,
            BorderBrush = (Avalonia.Media.IBrush)Resources["TesseraInputBorder"]!,
            BorderThickness = new Avalonia.Thickness(1),
            Items = { check, choose }
        };
        menu.Resources["MenuFlyoutItemBackgroundPointerOver"] = Resources["TesseraActionHover"];
        menu.Resources["MenuFlyoutItemBackgroundPressed"] = Resources["TesseraActionPressed"];
        menu.Open(anchor);
        e.Handled = true;
    }

    private async void DeleteConnection(object? sender, RoutedEventArgs e) => await WithNodes(async () => {
        if (NodeList.SelectedItem is not ConnectionRow { Node: { } node } ||
            catalog.Subscriptions.Any(s => s.Name == node.Group)) return;
        var isProxy = new Uri(node.Address).Scheme is "http" or "socks5";
        var kind = isProxy ? "прокси" : "сервер";
        bool disconnect = saved.Enabled && saved.Server == node.Address &&
            catalog.Nodes.Count(n => n.Address == node.Address) == 1;
        string message = $"«{node.Name}» будет удалён из списка.";
        if (disconnect) message += "\nЭто активное подключение. VPN будет выключен.";
        if (!await ConfirmRemoval($"Удалить {kind}?", message, "Удалить")) {
            NodesStatus.Text = "Удаление отменено.";
            return;
        }
        catalog.Nodes.Remove(node);
        ResetRemovedSelection([node]);
        catalog.Save();
        ReloadNodes();
        NodesStatus.Text = isProxy ? "Прокси удалён." : "Сервер удалён.";
    });

    private async void DeleteSubscription(object? sender, RoutedEventArgs e) => await WithNodes(async () => {
        if (NodeList.SelectedItem is not ConnectionRow { Subscription: { } sub }) return;
        var removed = catalog.Nodes.Where(n => n.Group == sub.Name).ToArray();
        bool disconnect = saved.Enabled && removed.Any(n => n.Address == saved.Server) &&
            catalog.Nodes.All(n => n.Group == sub.Name || n.Address != saved.Server);
        var message = $"Подписка «{sub.Name}» и её серверы будут удалены из списка.";
        if (disconnect) message += "\nАктивное подключение будет выключено.";
        if (!await ConfirmRemoval("Удалить подписку?", message, "Удалить")) {
            NodesStatus.Text = "Удаление отменено.";
            return;
        }
        catalog.Subscriptions.Remove(sub);
        catalog.Nodes.RemoveAll(n => n.Group == sub.Name);
        ResetRemovedSelection(removed);
        catalog.Save();
        ReloadNodes();
        NodesStatus.Text = "Подписка и её серверы удалены.";
    });
    private void ResetRemovedSelection(IEnumerable<Node> removed) {
        if(removed.Any(n=>n.Address==saved.Server) && catalog.Nodes.All(n=>n.Address!=saved.Server))
            Save(saved with {Enabled=false,Server=Profile.Initial.Server},false);
    }

    private async void RefreshSubscriptions(object? sender,RoutedEventArgs e) => await WithNodes(async ()=>{
        if(NodeList.SelectedItem is not ConnectionRow {Subscription:{ } sub}) return;
        var nodes=await Catalog.Fetch(sub, saved);
        catalog.Nodes.RemoveAll(n=>n.Group==sub.Name);
        catalog.Nodes.AddRange(nodes);
        catalog.Save();
        ReloadNodes();
        NodesStatus.Text=nodes.Any(node => node.XrayConfigPath is not null)
            ? $"Подписка обновлена · {nodes.Length} конфигов Xray. Выберите нужный узел."
            : $"Подписка обновлена · {nodes.Length} узлов.";
    });

    private async void PingNode(object? sender,RoutedEventArgs e) => await WithNodes(async ()=>{
        var rows=ServerRows.ToArray();
        if(rows.Length==0) { NodesStatus.Text="Добавьте подписку или сервер для проверки."; return; }
        PingAllButton.IsEnabled=false;
        try {
            foreach(var row in rows) row.Latency="Проверяю…";
            await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = 4 },
                async (row, token) => { await CheckNodeLatency(row, token); });
            NodesStatus.Text=$"Проверено узлов · {rows.Length}. HTTPS показывает ответ через прокси.";
        } finally { PingAllButton.IsEnabled=true; }
    });

    private async Task<string> CheckNodeLatency(ConnectionRow row, CancellationToken token)
    {
        var node = row.Node!;
        string result;
        try {
            if (node.XrayConfigPath is { } path) {
                long? elapsed = await UserXray.Test(XrayConfig.Read(path), token);
                result = elapsed is long delay ? $"HTTPS {delay} мс" : "Нет ответа";
            } else if (new Uri(node.Address).IsLoopback) {
                using var web = Engine.ProbeClient(new Uri(node.Address).Port, TimeSpan.FromSeconds(8));
                result = await Engine.CheckUpstream(web, token) ? "HTTPS OK" : "Нет ответа";
            } else {
                var elapsed = await Catalog.Ping(node);
                result = elapsed == 0 ? "TCP <1 мс" : $"TCP {elapsed} мс";
            }
        }
        catch (OperationCanceledException) { result = "Тайм-аут"; }
        catch (System.Net.Sockets.SocketException) { result = "Недоступен"; }
        catch (Exception) { result = "Ошибка запуска"; }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => {
            row.Latency = result;
            latencies[node.XrayConfigPath ?? node.Address] = result;
        });
        return result;
    }

    private async void ImportLegacy(object? sender,RoutedEventArgs e) => await WithNodes(async ()=>{
        var files=await StorageProvider.OpenFilePickerAsync(new() {Title="Выберите прежний proxy/config.json",
            FileTypeFilter=[new("JSON"){Patterns=["*.json"]}]});
        if(files.FirstOrDefault()?.TryGetLocalPath() is not string file) { NodesStatus.Text="Импорт отменён."; return; }
        var imported=await Migration.Import(file,saved,catalog);
        Save(imported,true);
        ClaudeGuard.IsChecked=saved.ProtectClaude;
        CliProxy.IsChecked=saved.CliProxy;
        MediaMode.IsChecked=saved.MediaThroughVpn;
        ReloadNodes();
        NodesStatus.Text="Профиль перенесён. Резервная копия зашифрована.";
    });
    private void MotionChanged(object? sender,RoutedEventArgs e) {
        if(ReduceMotion.IsChecked==true) Profile.Write(MotionFile,"1",true);
        else File.Delete(MotionFile);
        Tiles.SetAnimation(ReduceMotion.IsChecked!=true);
        StatusGlyph.SetAnimation(ReduceMotion.IsChecked != true);
    }
    private static readonly string[] Steps = [
        "На этом компьютере служба запускает локальный прокси и управляет защитой. Windows запросит права при установке.",
        "Добавьте подписку или SOCKS5, HTTP либо VLESS во вкладке VPN. Выберите узел и проверьте TCP.",
        "Закройте Claude перед включением защиты. Затем установите службу в верхней панели."
    ];
    private int step;
    private void NextStep(object? sender,RoutedEventArgs e) {
        if(++step>=Steps.Length) { Profile.Write(Path.Combine(Profile.Folder,"wizard-complete"),"1",true); Wizard.IsVisible=false; return; }
        WizardTitle.Text=$"Настройка · {step+1} из 3";
        WizardText.Text=Steps[step];
        if(step==2) WizardNext.Content="Готово";
    }
    private void ChangeTrayMemory(object? sender, RoutedEventArgs e) {
        try {
            if (UnloadInTray.IsChecked == true) Profile.Write(UnloadWindowFile,"1",true);
            else File.Delete(UnloadWindowFile);
        } catch (Exception ex) {
            UnloadInTray.IsChecked=File.Exists(UnloadWindowFile);
            Feedback.Text=ex.Message;
        }
    }

    private ZapretSettings? loadedZapSettings;
    private string? loadedZapPreset;
    private ZapretSettings ZapDraft() =>
        new(ZapGameMode.SelectedIndex,ZapTcpPorts.Text??"",ZapUdpPorts.Text??"",ZapIpSet.SelectedIndex);
    private bool HasZapretDraft() => ZapOptions.IsVisible && (ZapDraft() != loadedZapSettings
        || !Equals(ZapPreset.SelectedItem,loadedZapPreset));

    private void ReloadZapret() {
        var old=ZapPreset.SelectedItem as string;
        var options=ZapretRelease.Presets();
        ZapPreset.ItemsSource=options;
        var chosen=old??ZapretRelease.PreferredPreset();
        ZapPreset.SelectedItem=options.FirstOrDefault(x=>x==chosen)??options.FirstOrDefault(x=>x=="general (ALT).bat")??options.FirstOrDefault();
        loadedZapPreset=ZapPreset.SelectedItem as string;
        ZapOptions.IsVisible=ZapretSettings.Supported(ZapretRelease.Root);
        if(!ZapOptions.IsVisible) return;
        var settings=ZapretSettings.Load(ZapretRelease.Root);
        loadedZapSettings=settings;
        ZapGameMode.ItemsSource=new[]{"Выключен","TCP и UDP","Только TCP","Только UDP"};
        ZapIpSet.ItemsSource=new[]{"По списку IP","Выключен","Любой IP"};
        ZapGameMode.SelectedIndex=settings.GameMode;
        ZapIpSet.SelectedIndex=settings.IpSet;
        ZapTcpPorts.Text=settings.Tcp;
        ZapUdpPorts.Text=settings.Udp;
    }
    private void SaveZapretOptions(object? sender,RoutedEventArgs e) {
        try {
            if(ZapGameMode.SelectedIndex<0 || ZapIpSet.SelectedIndex<0) return;
            ZapDraft().Save(ZapretRelease.Root);
            loadedZapSettings=ZapDraft();
            ZapDetails.Text=ZapretRelease.ProcessState().Own ? "Настройки сохранены. Перезапусти Zapret, чтобы применить их."
                : "Настройки сохранены и применятся при запуске Zapret.";
        } catch(Exception ex) { ZapDetails.Text=ex.Message; }
    }
    private async void UpdateZapret(object? sender,RoutedEventArgs e) {
        if (ZapretBusy) return;
        ZapretRelease.Updating=true;
        UpdateZap.IsEnabled=StartZap.IsEnabled=StopZap.IsEnabled=ZapOptions.IsEnabled=false;
        try {
            ZapDetails.Text="Проверяю актуальную версию Flowseal…";
            var result=await ZapretRelease.Download();
            ZapDetails.Text=result.Updated ? $"Установлен Flowseal {result.Version}." : $"Новой версии нет. Установлен Flowseal {result.Version}.";
            if(result.Updated) ReloadZapret();
        } catch(IOException ex) { ZapDetails.Text=ex.Message; }
        catch(Exception) { ZapDetails.Text="Не удалось проверить версию Flowseal. Проверь доступ к GitHub."; }
        finally {ZapretRelease.Updating=false; Refresh();}
    }
    private async void CheckZapret(object? sender,RoutedEventArgs e) {
        ZapDetails.Text="Проверяю YouTube и Discord…";
        ZapDetails.Text=await ZapretRelease.Check();
    }
    private async void Diagnostics(object? sender,RoutedEventArgs e) {
        var target=await StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName="Tessera-diagnostics",
            DefaultExtension="zip",FileTypeChoices=[new("ZIP"){Patterns=["*.zip"]}] });
        if(target==null) return;
        await using var stream=await target.OpenWriteAsync();
        if(stream.CanSeek) stream.SetLength(0);
        using var zip=new ZipArchive(stream,ZipArchiveMode.Create,true);
        void Add(string name,string data) {
            using var writer=new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(data);
        }
        Add("versions.txt",$"{Environment.OSVersion}\n.NET {Environment.Version}\nsing-box 1.12.12\nFlowseal "+
            (File.Exists(Path.Combine(ZapretRelease.Root,"release.txt"))?File.ReadAllText(Path.Combine(ZapretRelease.Root,"release.txt")):"—"));
        Add("profile.json",JsonSerializer.Serialize(new {saved.Enabled,saved.ProtectClaude,saved.ProtectChat,
            saved.MediaThroughVpn,saved.CliProxy,saved.Engine,Domains=saved.Domains.Length,Apps=saved.Apps.Length},Profile.Json));
        Add("status.txt",runtime.Current.Details+"\n"+GuardResult.Text+"\n"+ZapStatus.Text);
        Feedback.Text="Диагностика сохранена.";
    }
    private Task<bool> ConfirmRemoval(string title, string message, string action)
    {
        var no = DialogButton("Отмена");
        no.IsCancel = true;
        var yes = DialogButton(action, primary: true);
        var dialog = CreateThemedDialog(title);
        dialog.Width = 440;
        dialog.SizeToContent = SizeToContent.Height;
        dialog.CanResize = false;
        dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(18), Spacing = 16, Children = {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { no, yes } }
            } };
        dialog.Opened += (_, _) => no.Focus();
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        return dialog.ShowDialog<bool>(this);
    }

    private async void UninstallClick(object? sender,RoutedEventArgs e) {
        if(!OperatingSystem.IsWindows()) return;
        if(!await ConfirmRemoval("Удаление Tessera","Служба, правила защиты и локальные настройки будут удалены.","Удалить Tessera")) return;
        try {
            if(!OperatingSystem.IsWindows()) return;
            await Removal.RemoveAsync();
            if(Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime app)
                app.Shutdown();
        } catch(Exception ex) { Feedback.Text=ex.Message; }
    }
}
