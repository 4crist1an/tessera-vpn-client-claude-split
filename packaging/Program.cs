using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

if (args is ["test", var ui, var engine]) {
    await RoutingTest.Run(Path.GetFullPath(ui), Path.GetFullPath(engine));
    return;
}
if (args is ["test-xray", var xrayUi, var xrayEngine]) {
    await RoutingTest.RunXray(Path.GetFullPath(xrayUi), Path.GetFullPath(xrayEngine));
    return;
}
if (args is not ["build", var rid]) throw new ArgumentException("build <win-x64|osx-arm64|osx-x64> | test <app> <sing-box>");
var (platform, hash) = rid switch {
    "win-x64" => ("windows-amd64","352C69526B76CD199539C0E02B4042D1ACC109CDE3A0A671A40AF4E24290FAA4"),
    "osx-arm64" => ("darwin-arm64","B85881FDB9A10FBE2BC0DEDB6C36A03AF9C31AEC870654D0BB49BAB2B8E1F58A"),
    "osx-x64" => ("darwin-amd64","D01EBFD7C1AD3EA559B89451A3643B662EB90ED4C78BCA93BB4DDECDEB2BB01A"),
    _ => throw new ArgumentException(rid)
};
var repo = Directory.GetCurrentDirectory();
var project = Path.Combine(repo,"desktop","ClaudeSplit.csproj");
if (!File.Exists(project)) throw new IOException("Запустите сборку из корня репозитория.");
var windows = rid.StartsWith("win");
var artifacts = Path.Combine(repo,"artifacts");
var output = Directory.CreateDirectory(Path.Combine(artifacts,"packages")).FullName;
var stage = Directory.CreateDirectory(Path.Combine(artifacts,"stage-" + Guid.NewGuid().ToString("N"))).FullName;
var archiveName = $"sing-box-1.12.12-{platform}" + (windows ? ".zip" : ".tar.gz");
var cache = Path.Combine(artifacts,archiveName);
var bundle = Path.Combine(stage,"Tessera.app","Contents");
var tempArchive = Path.Combine(output, Guid.NewGuid().ToString("N"));
try {
    if (!File.Exists(cache)) {
        using var web = new HttpClient();
        using var response = await web.GetStreamAsync("https://github.com/SagerNet/sing-box/releases/download/v1.12.12/" + archiveName);
        var download = cache + "." + Guid.NewGuid().ToString("N");
        try {
            await using (var file = File.Create(download)) await response.CopyToAsync(file);
            File.Move(download, cache);
        } finally { File.Delete(download); }
    }
    using var input = File.OpenRead(cache);
    if (Convert.ToHexString(await SHA256.HashDataAsync(input)) != hash) throw new IOException("Неверный SHA-256: " + cache);
    input.Position = 0;
    var publish = new ProcessStartInfo("dotnet") { UseShellExecute = false, ArgumentList = {
        "publish", project, "-c","Release","-r",rid,"--self-contained","true","-o",windows ? stage : Path.Combine(bundle,"MacOS"),
        "-p:DebugType=None","-p:DebugSymbols=false" } };
    if (windows) {
        publish.ArgumentList.Add("-p:PublishSingleFile=true");
        publish.ArgumentList.Add("-p:IncludeNativeLibrariesForSelfExtract=true");
    }
    using var child = Process.Start(publish)!;
    await child.WaitForExitAsync();
    if (child.ExitCode != 0) throw new IOException("Ошибка dotnet publish.");
    var binary = windows ? "sing-box.exe" : "sing-box";
    var resources = windows ? stage : Directory.CreateDirectory(Path.Combine(bundle,"Resources")).FullName;
    void Extract(string name, Stream data) {
        if (name != binary && name != "LICENSE") return;
        using var target = File.Create(name == binary ? Path.Combine(resources,binary) : Path.Combine(stage,"LICENSE-sing-box"));
        data.CopyTo(target);
    }
    if (windows) {
        using var zip = new ZipArchive(input,ZipArchiveMode.Read,true);
        foreach (var entry in zip.Entries) {
            using var data = entry.Open();
            Extract(entry.Name,data);
        }
    } else {
        using var gzip = new GZipStream(input,CompressionMode.Decompress,true);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is {} entry)
            if (entry.DataStream != null) Extract(Path.GetFileName(entry.Name),entry.DataStream);
        File.Copy(Path.Combine(repo,"packaging","Info.plist"),Path.Combine(bundle,"Info.plist"));
    }
    if (!File.Exists(Path.Combine(resources,binary))) throw new IOException("Архив движка неполон.");
    if (windows) await PackageXray(artifacts, stage);
    File.Copy(Path.Combine(repo,"LICENSE"),Path.Combine(stage,"LICENSE-ClaudeSplit"));
    File.Copy(Path.Combine(repo,"README.md"),Path.Combine(stage,"README.md"));
    if (windows) ZipFile.CreateFromDirectory(stage,tempArchive,CompressionLevel.Optimal,false);
    else {
        using var file = File.Create(tempArchive);
        using var gzip = new GZipStream(file,CompressionLevel.Optimal);
        using var tar = new TarWriter(gzip);
        foreach (var path in Directory.EnumerateFiles(stage,"*",SearchOption.AllDirectories)) {
            var name = Path.GetRelativePath(stage,path).Replace('\\','/');
            using var data = File.OpenRead(path);
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            if (name.EndsWith("/Tessera") || name.EndsWith("/sing-box"))
                mode |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile,name) { Mode = mode, DataStream = data });
        }
    }
    var final = Path.Combine(output,$"Tessera-{rid}" + (windows ? ".zip" : ".tar.gz"));
    File.Move(tempArchive,final,true);
    Console.WriteLine(final);
} finally {
    Directory.Delete(stage,true);
    File.Delete(tempArchive);
}

static async Task PackageXray(string artifacts, string destination)
{
    const string version = "26.11.9";
    const string archiveHash = "1262522266337B824F07BEB8E1375786B437683B3890105469088F8E17E0A69D";
    string cached = Path.Combine(artifacts, $"xray-{version}-windows-x64.zip");
    if (!File.Exists(cached)) {
        using var web = new HttpClient();
        using var response = await web.GetStreamAsync(
            $"https://github.com/XTLS/Xray-core/releases/download/v{version}/Xray-windows-64.zip");
        var download = cached + "." + Guid.NewGuid().ToString("N");
        try {
            await using (var output = File.Create(download)) await response.CopyToAsync(output);
            File.Move(download, cached);
        } finally { File.Delete(download); }
    }
    using var file = File.OpenRead(cached);
    if (Convert.ToHexString(await SHA256.HashDataAsync(file)) != archiveHash)
        throw new IOException("Архив Xray не соответствует контрольной сумме.");
    file.Position = 0;
    using var archive = new ZipArchive(file, ZipArchiveMode.Read);
    foreach (string name in new[] { "xray.exe", "geoip.dat", "geosite.dat", "LICENSE" }) {
        var entry = archive.GetEntry(name) ?? throw new IOException($"В пакете Xray отсутствует {name}.");
        entry.ExtractToFile(Path.Combine(destination, name == "LICENSE" ? "LICENSE-Xray" : name));
    }
}
