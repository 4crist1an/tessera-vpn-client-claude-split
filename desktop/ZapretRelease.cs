using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeSplit;

internal static class ZapretRelease
{
    public static string Root => Path.Combine(Profile.Folder,"zapret");
    public static string LogPath => Path.Combine(Profile.Folder,"zapret.log");
    internal static bool Changing { get; private set; }
    internal static bool Updating { get; set; }
    internal static string? PreferredPreset() {
        var presets = Presets();
        var path = Path.Combine(Profile.Folder,"preset.txt");
        var saved = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        return presets.FirstOrDefault(x => x == saved) ?? presets.FirstOrDefault(x => x == "general (ALT).bat")
            ?? presets.FirstOrDefault();
    }

    internal static async Task<string> Change(bool start, string? preset = null) {
        if (Changing || Updating) return "Zapret уже применяет изменения.";
        Changing = true;
        try {
            if (!start) {
                if (!ProcessState().Own) return "Ядро Tessera остановлено.";
                using var stop = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) {
                    UseShellExecute=true, Verb="runas", ArgumentList={"--stop-flowseal",Root}
                }) ?? throw new IOException("Не удалось открыть помощник остановки Zapret.");
                await stop.WaitForExitAsync();
                return stop.ExitCode == 0 && !ProcessState().Own
                    ? "Ядро Tessera остановлено." : "Не удалось остановить ядро Tessera.";
            }
            if (preset is null) return "Скачай пакет Flowseal и выбери пресет.";
            var existing = ScanProcesses();
            if (existing.External) return "Работает другая установка Zapret. Останови её перед запуском пресета Tessera.";
            using var helper = Start(preset);
            int? observed = null;
            for (int i=0; i<30; i++) {
                if (helper.HasExited && helper.ExitCode != 0)
                    return $"Помощник Zapret завершился с кодом {helper.ExitCode}. Проверь «Логи Zapret».";
                var ids = ScanProcesses().Own;
                if (observed is int pid && ids.Contains(pid)) {
                    Profile.Write(Path.Combine(Profile.Folder,"preset.txt"),preset,true);
                    return $"Активный пресет · {preset}";
                }
                observed = ids.Except(existing.Own).Select(id => (int?)id).FirstOrDefault();
                await Task.Delay(350);
            }
            return "Ядро не подтвердило запуск. Подробности в «Логах Zapret».";
        } catch (Exception ex) { return ex.Message; }
        finally { Changing = false; }
    }
    public static string[] Presets() => Directory.Exists(Root)
        && Core(Root)!=null ? Directory.EnumerateFiles(Root,"general*.bat").Select(Path.GetFileName).OfType<string>().Order().ToArray() : [];
    public static async Task<UpdateResult> Download() {
        using var web=new HttpClient { Timeout=TimeSpan.FromSeconds(60),MaxResponseContentBufferSize=32*1024*1024 };
        web.DefaultRequestHeaders.UserAgent.ParseAdd("Tessera/1.0");
        return await Download(web, Root, () => ProcessState().Own);
    }

    internal sealed record UpdateResult(string Version, bool Updated);

    internal static async Task<UpdateResult> Download(HttpClient web, string root, Func<bool> isRunning) {
        var releaseFile = Path.Combine(root, "release.txt");
        var installed = File.Exists(releaseFile) ? File.ReadAllText(releaseFile).Trim() : null;
        using var latest=await web.GetAsync("https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases/latest");
        string tag, url, expected;
        if(latest.IsSuccessStatusCode) {
            using var release=JsonDocument.Parse(await latest.Content.ReadAsStringAsync());
            tag=release.RootElement.GetProperty("tag_name").GetString()!;
            if (installed is { Length: > 0 } && IsCurrent(installed, tag))
                return new UpdateResult(installed, false);
            var asset=release.RootElement.GetProperty("assets").EnumerateArray().First(a=>
                a.GetProperty("name").GetString()!.EndsWith(".zip",StringComparison.OrdinalIgnoreCase));
            url=asset.GetProperty("browser_download_url").GetString()!;
            expected=asset.GetProperty("digest").GetString()!;
        } else if((int)latest.StatusCode is 403 or 429 && !Directory.Exists(root)) {
            tag="2.0.0";
            url="https://github.com/Flowseal/zapret-discord-youtube/releases/download/2.0.0/zapret-discord-youtube-2.0.0.zip";
            expected="sha256:d684dd566ff286a4c4fc5615e06455058859f01e98142e2853468a9509ac3d70";
        } else throw new IOException($"GitHub API вернул {(int)latest.StatusCode}.");
        if(!url.StartsWith("https://github.com/Flowseal/zapret-discord-youtube/releases/download/",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Неожиданный адрес архива.");
        if (isRunning()) throw new IOException("Сначала останови ядро Tessera, затем запусти обновление.");
        var bytes=await web.GetByteArrayAsync(url);
        var sha="sha256:"+Convert.ToHexString(SHA256.HashData(bytes));
        if(!sha.Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Контрольная сумма Flowseal не совпала.");
        var stage=root+"-"+Guid.NewGuid().ToString("N");
        var previous=stage+"-previous";
        try {
            using var zip=new ZipArchive(new MemoryStream(bytes));
            if(zip.Entries.Sum(e=>e.Length)>128*1024*1024) throw new IOException("Релиз слишком большой.");
            Directory.CreateDirectory(stage);
            zip.ExtractToDirectory(stage);
            var preset=Directory.EnumerateFiles(stage,"general*.bat",SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new IOException("В релизе отсутствуют пресеты.");
            var source=Path.GetDirectoryName(preset)!;
            if(Core(source)==null) throw new IOException("В архиве отсутствует ядро или необходимый набор Lua.");
            var metadata=Directory.EnumerateFiles(source,"version.json",SearchOption.AllDirectories).FirstOrDefault();
            if(metadata!=null) using(JsonDocument.Parse(File.ReadAllBytes(metadata))) { }
            File.WriteAllText(Path.Combine(source,"release.txt"),tag);
            if (isRunning()) throw new IOException("Ядро Tessera запустилось во время загрузки. Останови его и повтори обновление.");
            ZapretSettings.Preserve(root, source);
            if(Directory.Exists(root)) Directory.Move(root,previous);
            try { Directory.Move(source,root); }
            catch { if(Directory.Exists(previous)) Directory.Move(previous,root); throw; }
            if(Directory.Exists(previous)) Directory.Delete(previous,true);
            return new UpdateResult(tag, true);
        } finally { if(Directory.Exists(stage)) Directory.Delete(stage,true); }
    }
    private static bool IsCurrent(string installed, string latest) {
        var local = installed.TrimStart('v', 'V');
        var remote = latest.TrimStart('v', 'V');
        if (local.Equals(remote, StringComparison.OrdinalIgnoreCase)) return true;
        if (!Version.TryParse(local, out var localVersion) || !Version.TryParse(remote, out var remoteVersion))
            return false;
        static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build,0), Math.Max(v.Revision,0));
        return Normalize(localVersion) >= Normalize(remoteVersion);
    }
    public static async Task<string> Check() {
        using var web=new HttpClient(new HttpClientHandler { UseProxy=false }) { Timeout=TimeSpan.FromSeconds(5) };
        async Task<string> Test(string name,string host) {
            try { using var response=await web.GetAsync(host,HttpCompletionOption.ResponseHeadersRead); return $"{name} HTTP {(int)response.StatusCode}"; }
            catch(HttpRequestException) { return $"{name} недоступен"; }
            catch(TaskCanceledException) { return $"{name} тайм-аут"; }
        }
        return string.Join(" · ",await Task.WhenAll(Test("YouTube","https://www.youtube.com/"),Test("Discord","https://discord.com/")));
    }
    private static string[] Cores => ["winws2","winws"];

    public static string? Core(string root) {
        if(File.Exists(Path.Combine(root,"bin","winws2.exe"))) {
            if(!new[]{"blobs.lua","zapret-lib.lua","zapret-antidpi.lua"}.All(
                name=>File.Exists(Path.Combine(root,"lua",name)))) return null;
            return "winws2";
        }
        return File.Exists(Path.Combine(root,"bin","winws.exe")) ? "winws" : null;
    }

    private static bool IsOwn(System.Diagnostics.Process process,string root) {
        // QueryFullProcessImageName accepts a limited-information handle across UAC.
        if(!OperatingSystem.IsWindows()) return false;
        using var handle=OpenProcess(0x1000,false,process.Id);
        if(handle.IsInvalid) return false;
        var path=new System.Text.StringBuilder(32768);
        int size=path.Capacity;
        return QueryFullProcessImageName(handle,0,path,ref size)
            && Cores.Any(core=>path.ToString().Equals(Path.Combine(root,"bin",core+".exe"),StringComparison.OrdinalIgnoreCase));
    }

    public static (bool Own,bool External) ProcessState() {
        var (ids,other)=ScanProcesses();
        return (ids.Count!=0,other);
    }

    internal static (HashSet<int> Own,bool External) ScanProcesses() {
        var own=new HashSet<int>();
        bool other=false;
        foreach(var name in Cores)
            foreach(var p in System.Diagnostics.Process.GetProcessesByName(name)) using(p) {
                if(IsOwn(p,Root)) own.Add(p.Id);
                else other=true;
            }
        return (own,other);
    }

    public static System.Diagnostics.Process Start(string preset) {
        ValidatePreset(preset);
        return System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) {
            UseShellExecute=true, Verb="runas", ArgumentList={"--start-flowseal",preset}
        }) ?? throw new IOException("Не удалось запустить помощник Zapret.");
    }

    internal static async Task StartElevated(string preset) {
        ValidatePreset(preset);
        var state=ProcessState();
        if(state.External) throw new IOException("Работает другая установка Zapret.");
        if(state.Own) Stop(Root);

        var scriptName=$"tessera-{Guid.NewGuid():N}.bat";
        var scriptPath=Path.Combine(Root,scriptName);
        using (var file=await OpenLogForRun())
        using (var writer=new StreamWriter(file,new UTF8Encoding(false)))
            writer.WriteLine($"[{DateTime.Now:HH:mm:ss}] Zapret · {preset}");
        try {
            File.WriteAllBytes(scriptPath,ForegroundPreset(File.ReadAllBytes(Path.Combine(Root,preset))));
            using var launcher=LaunchForeground(Root,scriptName,LogPath);
        } catch(Exception e) {
            File.Delete(scriptPath);
            File.AppendAllText(LogPath,e.Message+Environment.NewLine);
            throw;
        }
    }

    private static async Task<FileStream> OpenLogForRun() {
        for(int attempt=0;;attempt++) {
            try { return new FileStream(LogPath,FileMode.Create,FileAccess.Write,FileShare.Read); }
            catch(IOException) when(attempt<20) { await Task.Delay(100); }
        }
    }

    internal static byte[] ForegroundPreset(byte[] original) {
        // Latin1 round-trips the script's original bytes, regardless of its code page.
        var script=Encoding.Latin1.GetString(original);
        var launch=new Regex(@"(?im)^([ \t]*)start[ \t]+""[^""\r\n]*""[ \t]+(?:/min[ \t]+)?(?=""%BIN%winws2?\.exe""[ \t])");
        if(launch.Matches(script).Count!=1) throw new IOException("В пресете не найдена поддерживаемая команда запуска Flowseal.");
        return Encoding.Latin1.GetBytes(launch.Replace(script,"$1",1));
    }

    internal static System.Diagnostics.Process LaunchForeground(string directory,string scriptName,string logPath) {
        var wrapperName=Path.GetFileNameWithoutExtension(scriptName)+"-run.bat";
        var wrapperPath=Path.Combine(directory,wrapperName);
        File.WriteAllText(wrapperPath,
            $"@echo off\r\ncall {scriptName} <nul >> \"%TESSERA_ZAPRET_LOG%\" 2>&1\r\n"+
            "set \"TESSERA_EXIT=%errorlevel%\"\r\n"+
            ">> \"%TESSERA_ZAPRET_LOG%\" echo [Zapret] Exit code: %TESSERA_EXIT%\r\n"+
            $"cd /d \"%~dp0\"\r\n(del /q {scriptName} \"%~f0\" & exit %TESSERA_EXIT%)\r\n");
        var info=new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"cmd.exe")) {
            WorkingDirectory=directory, UseShellExecute=false, CreateNoWindow=true,
            Arguments="/d /c "+wrapperName
        };
        info.Environment["NO_UPDATE_CHECK"]="1";
        info.Environment["TESSERA_ZAPRET_LOG"]=logPath;
        try {
            return System.Diagnostics.Process.Start(info) ?? throw new IOException("Не удалось запустить пресет.");
        } catch {
            File.Delete(wrapperPath);
            throw;
        }
    }

    internal static string ReadLog() {
        try {
            using var stream=new FileStream(LogPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(stream.Length>48*1024) stream.Seek(-48*1024,SeekOrigin.End);
            using var reader=new StreamReader(stream);
            if(stream.Position!=0) reader.ReadLine();
            return reader.ReadToEnd().TrimEnd();
        } catch(IOException) { return ""; }
        catch(UnauthorizedAccessException) { return ""; }
    }

    private static void ValidatePreset(string preset) {
        if(!Presets().Contains(preset) || !System.Text.RegularExpressions.Regex.IsMatch(preset,@"^general[ A-Za-z0-9()._-]*\.bat$"))
            throw new IOException("Выбери пресет Flowseal.");
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(int access,bool inherit,int id);
    [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(Microsoft.Win32.SafeHandles.SafeProcessHandle handle,int flags,
        System.Text.StringBuilder name,ref int length);

    public static void Stop(string root) {
        if(!Path.IsPathFullyQualified(root)||Path.GetFileName(root)!="zapret"||Path.GetFileName(Path.GetDirectoryName(root))!="Tessera")
            throw new IOException("Неизвестный каталог zapret.");

        foreach(var name in Cores)
            foreach(var process in System.Diagnostics.Process.GetProcessesByName(name)) using(process) {

                if(IsOwn(process,root)) {
                    process.Kill(true);
                    if (!process.WaitForExit(4000))
                        throw new IOException("Ядро Zapret не завершилось.");
                }
            }
    }
}
