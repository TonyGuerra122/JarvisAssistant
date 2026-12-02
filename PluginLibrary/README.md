# Jarvis.PluginLibrary

SDK para criar plugins do J.A.R.V.I.S. Implemente `IJarvisCommand` (com construtor sem parâmetros) num projeto
cujo `AssemblyName` seja o id do plugin (`^[a-z0-9_]{1,64}$`).

```xml
<PackageReference Include="Jarvis.PluginLibrary" Version="1.0.0" ExcludeAssets="runtime" />
```

`ExcludeAssets="runtime"` é obrigatório: o SDK vem do app, e uma cópia dentro do plugin faz o `IJarvisCommand`
virar "outro tipo", então nenhum comando é reconhecido.

```csharp
using PluginLibrary.Sdk;

public sealed class OlaCommand : IJarvisCommand
{
    public string Name => "ola";
    public string Description => "Cumprimenta o usuário.";
    public bool RequiresConfirmation => false;
    public Task<string> ExecuteAsync(CommandContext context, CancellationToken ct) => Task.FromResult("Olá!");
}
```

A versão do pacote acompanha o `SdkInfo.Version` (hoje 1). Veja o registro de plugins para publicar.
