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
                var manifest = await FetchManifestAsync(registry, id, ct);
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

    // ------------------------------------------------------------------ catálogo (tela de plugins do HUD)

    /// <summary>Um plugin do registro, com o que o app sabe dele neste computador.</summary>
    public sealed record CatalogItem(PluginManifest Manifest, bool Compatible, string? InstalledVersion, bool Enabled)
    {
        /// <summary>Instalado e o registro tem outra versão: atualiza sozinho no próximo início (se estiver liberado).</summary>
        public bool HasUpdate => InstalledVersion is not null && InstalledVersion != Manifest.Version;
    }

    private Task<PluginManifest?> FetchManifestAsync(string registry, string id, CancellationToken ct) =>
        _http.GetFromJsonAsync<PluginManifest>(
            $"https://raw.githubusercontent.com/{registry}/{RegistryBranch}/plugins/{id}/manifest.json", ct);

    /// <summary>Versão gravada pela última instalação feita pelo marketplace; null se não foi instalado por ele.</summary>
    private static string? InstalledVersionOf(string id)
    {
        try
        {
            var marker = Path.Combine(PluginLoader.Folder, id, MarkerName);
            return File.Exists(marker) ? File.ReadAllText(marker).Split('|')[0] : null;
        }
        catch { return null; }
    }

    /// <summary>Lista os plugins do registro (<c>plugins/*</c>). Lança se o registro não está configurado ou sem rede.</summary>
    public async Task<List<CatalogItem>> ListAsync(CancellationToken ct = default)
    {
        if (Registry is not { } registry) throw new InvalidOperationException("MarketplaceRepo não configurado.");

        // A API de conteúdo do GitHub lista as pastas; o limite anônimo (60/h) sobra para uma consulta por abertura da tela.
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{registry}/contents/plugins?ref={RegistryBranch}");
        req.Headers.UserAgent.ParseAdd("JarvisAssistant");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var ids = new List<string>();
        using (var doc = await System.Text.Json.JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct))
        {
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.GetProperty("type").GetString() != "dir") continue;
                var name = e.GetProperty("name").GetString();
                if (name is not null && IdPattern().IsMatch(name)) ids.Add(name);
            }
        }

        var enabled = new HashSet<string>(config.EnabledPlugins, StringComparer.OrdinalIgnoreCase);
        var items = await Task.WhenAll(ids.Select(async id =>
        {
            try
            {
                var m = await FetchManifestAsync(registry, id, ct);
                if (m is null || !m.Id.Equals(id, StringComparison.Ordinal)) return null;
                return new CatalogItem(m, m.SdkVersion == SdkInfo.Version, InstalledVersionOf(id), enabled.Contains(id));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error($"Marketplace: manifesto de \"{id}\" ilegível", ex);
                return null;
            }
        }));
        return [.. items.OfType<CatalogItem>().OrderBy(i => i.Manifest.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>Baixa e instala um plugin do registro, com as mesmas verificações do início do app. Lança em caso de falha.</summary>
    public async Task InstallOneAsync(string id, CancellationToken ct = default)
    {
        if (!IdPattern().IsMatch(id)) throw new InvalidDataException($"id inválido: {id}");
        if (Registry is not { } registry) throw new InvalidOperationException("MarketplaceRepo não configurado.");
        var manifest = await FetchManifestAsync(registry, id, ct) ?? throw new InvalidDataException("manifesto vazio");
        if (manifest.SdkVersion != SdkInfo.Version)
            throw new InvalidDataException($"o plugin usa o SDK {manifest.SdkVersion} e o app usa {SdkInfo.Version}");
        await InstallAsync(id, manifest, ct);
    }

    /// <summary>Apaga os arquivos do plugin. Se ele já foi carregado nesta sessão a DLL fica travada: devolve false.</summary>
    public static bool TryDelete(string id)
    {
        if (!IdPattern().IsMatch(id)) return false;
        try
        {
            var dir = Path.Combine(PluginLoader.Folder, id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            return true;
        }
        catch { return false; }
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
