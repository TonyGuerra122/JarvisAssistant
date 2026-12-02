using ServiceLibrary.Plugins;

namespace ServiceLibrary;

// Tela de plugins do HUD: lista o registro, instala e remove. Instalar/remover só mexe em EnabledPlugins e nos
// arquivos; os plugins são carregados no início (RunBootSequenceAsync), então a mudança vale depois de reiniciar.
public sealed partial class Assistant
{
    private readonly SemaphoreSlim _pluginGate = new(1, 1);

    /// <summary>Lista o registro e manda o catálogo para o HUD (mensagem <c>plugins</c>).</summary>
    public async Task SendPluginCatalogAsync(string? notice = null)
    {
        await _pluginGate.WaitAsync();
        try
        {
            _post(new { type = "plugins", status = "loading" });
            try
            {
                var items = await new MarketplaceService(_config).ListAsync();
                _post(new
                {
                    type = "plugins",
                    status = "ok",
                    notice,
                    items = items.Select(i => new
                    {
                        id = i.Manifest.Id,
                        name = i.Manifest.Name,
                        version = i.Manifest.Version,
                        author = i.Manifest.Author,
                        description = i.Manifest.Description,
                        repo = i.Manifest.Repo,
                        compatible = i.Compatible,
                        installedVersion = i.InstalledVersion,
                        enabled = i.Enabled,
                        hasUpdate = i.HasUpdate,
                    }),
                });
            }
            catch (Exception ex)
            {
                Log.Error("Marketplace: não consegui listar os plugins", ex);
                _post(new
                {
                    type = "plugins",
                    status = "error",
                    message = string.IsNullOrWhiteSpace(_config.MarketplaceRepo)
                        ? "Nenhum registro configurado (MarketplaceRepo no config.json)."
                        : "Não consegui acessar o registro de plugins. Verifique a conexão.",
                });
            }
        }
        finally { _pluginGate.Release(); }
    }

    /// <summary>Baixa o plugin, libera no config e atualiza a tela.</summary>
    public async Task InstallPluginAsync(string id)
    {
        string? notice;
        try
        {
            await new MarketplaceService(_config).InstallOneAsync(id);
            if (!_config.EnabledPlugins.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                _config.EnabledPlugins.Add(id);
                _config.Save();
            }
            Log.Info($"Marketplace: {id} instalado pela tela de plugins");
            notice = "Plugin instalado. Reinicie o Jarvis para ativar.";
        }
        catch (Exception ex)
        {
            Log.Error($"Marketplace: falha ao instalar \"{id}\"", ex);
            notice = $"Não consegui instalar \"{id}\": {ex.Message}";
        }
        await SendPluginCatalogAsync(notice);
    }

    /// <summary>Tira o plugin da lista liberada e apaga os arquivos (se não estiverem em uso).</summary>
    public async Task RemovePluginAsync(string id)
    {
        _config.EnabledPlugins.RemoveAll(p => p.Equals(id, StringComparison.OrdinalIgnoreCase));
        _config.Save();
        var deleted = MarketplaceService.TryDelete(id);
        Log.Info($"Marketplace: {id} removido ({(deleted ? "arquivos apagados" : "em uso, sai no próximo início")})");
        await SendPluginCatalogAsync("Plugin removido. Reinicie o Jarvis para descarregá-lo.");
    }
}
