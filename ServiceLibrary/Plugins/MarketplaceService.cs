using PluginLibrary.Sdk;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ServiceLibrary.Plugins;

/// <summary>
/// Manifesto de um plugin no registro central (<c>plugins/&lt;id&gt;/manifest.json</c>), no estilo do winget-pkgs.
/// O código do plugin vive no repositório dele (<see cref="Repo"/>); o registro só aponta para um zip de Release
/// e fixa o SHA-256 dele. Atualizar um plugin = PR no registro com a nova versão, URL e hash.
/// </summary>
public sealed record PluginManifest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("sdkVersion")] int SdkVersion,
    [property: JsonPropertyName("repo")] string Repo,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>
/// Baixa e atualiza os plugins de <see cref="AppConfig.EnabledPlugins"/> a partir de um registro central
/// (<see cref="AppConfig.MarketplaceRepo"/>) que só contém manifestos. Cada plugin vem do Release do repositório
/// dele. Nada é instalado sem estar na lista do usuário, sem o SHA-256 do registro conferir ou se o zip não vier
/// de um Release do repositório declarado no manifesto.
/// </summary>
public sealed partial class MarketplaceService(AppConfig config, HttpClient? http = null)
{
    private const string MarkerName = ".marketplace";
    private const string RegistryBranch = "main";
    private const long MaxZipBytes = 100L * 1024 * 1024;

    private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[\w.-]+/[\w.-]+$")]
    private static partial Regex RepoPattern();

    /// <summary>"dono/nome" ou a URL completa do GitHub; null se o registro não está configurado.</summary>
    private string? Registry
    {
        get
        {
            var r = config.MarketplaceRepo.Trim().TrimEnd('/');
            if (r.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) r = r["https://github.com/".Length..];
            return RepoPattern().IsMatch(r) ? r : null;
        }
    }

    /// <summary>Instala/atualiza os plugins liberados. Nunca lança: falha de rede mantém o que já está instalado.</summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        if (config.EnabledPlugins.Count == 0) return;
        if (Registry is not { } registry)
        {
            if (!string.IsNullOrWhiteSpace(config.MarketplaceRepo)) Log.Error($"MarketplaceRepo inválido: {config.MarketplaceRepo}");
            return;
        }

        foreach (var id in config.EnabledPlugins)
        {
            try
            {
                if (!IdPattern().IsMatch(id)) { Log.Error($"Marketplace: id inválido na configuração: {id}"); continue; }
                var manifest = await _http.GetFromJsonAsync<PluginManifest>(
                    $"https://raw.githubusercontent.com/{registry}/{RegistryBranch}/plugins/{id}/manifest.json", ct);
                if (manifest is null) continue;
                await InstallAsync(id, manifest, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Sem rede ou plugin ausente no registro: mantém a versão já instalada.
                Log.Error($"Marketplace: não foi possível sincronizar \"{id}\"", ex);
            }
        }
    }

    private async Task InstallAsync(string wantedId, PluginManifest entry, CancellationToken ct)
    {
        if (!entry.Id.Equals(wantedId, StringComparison.Ordinal))
            throw new InvalidDataException($"manifesto de {wantedId} declara id {entry.Id}");
        if (!RepoPattern().IsMatch(entry.Repo)) throw new InvalidDataException($"repo inválido: {entry.Repo}");
        if (entry.SdkVersion != SdkInfo.Version)
        {
            Log.Info($"Marketplace: {entry.Id} usa o SDK {entry.SdkVersion} (o app usa {SdkInfo.Version}); ignorado");
            return;
        }
        // Só aceita zips publicados nos Releases do repositório que o próprio manifesto declara.
        if (!entry.Url.StartsWith($"https://github.com/{entry.Repo}/releases/download/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"URL fora do repositório do plugin ({entry.Repo}): {entry.Url}");

        var target = Path.Combine(PluginLoader.Folder, entry.Id);
        var marker = Path.Combine(target, MarkerName);
        var stamp = $"{entry.Version}|{entry.Sha256.ToLowerInvariant()}";
        if (File.Exists(marker) && await File.ReadAllTextAsync(marker, ct) == stamp) return;

        Log.Info($"Marketplace: baixando {entry.Id} {entry.Version}");
        var work = Path.Combine(PluginLoader.Folder, ".staging", entry.Id);
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var zipPath = Path.Combine(work, "pacote.zip");
        var extracted = Path.Combine(work, "conteudo");

        try
        {
            using (var resp = await _http.GetAsync(entry.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentLength > MaxZipBytes) throw new InvalidDataException("pacote grande demais");
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(zipPath);
                await src.CopyToAsync(dst, ct);
            }

            await using (var fs = File.OpenRead(zipPath))
            {
                if (fs.Length > MaxZipBytes) throw new InvalidDataException("pacote grande demais");
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
                if (!hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 não confere; pacote descartado");
            }

            ExtractSafely(zipPath, extracted);
            if (!File.Exists(Path.Combine(extracted, entry.Id + ".dll")))
                throw new InvalidDataException($"{entry.Id}.dll não está no pacote");

            await File.WriteAllTextAsync(Path.Combine(extracted, MarkerName), stamp, ct);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.Move(extracted, target);
            Log.Info($"Marketplace: {entry.Id} {entry.Version} instalado");
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* limpeza: não atrapalha */ }
        }
    }

    /// <summary>Extrai recusando entradas que escapem da pasta de destino (zip-slip).</summary>
    private static void ExtractSafely(string zipPath, string dest)
    {
        Directory.CreateDirectory(dest);
        var root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var e in zip.Entries)
        {
            var path = Path.GetFullPath(Path.Combine(dest, e.FullName));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"entrada suspeita no zip: {e.FullName}");
            if (e.FullName.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            e.ExtractToFile(path, overwrite: true);
        }
    }
}
