using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Como.Jellyfin;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<BasePluginConfiguration>(paths, serializer), IHasWebPages
{
    public override string Name => "COMO";
    public override Guid Id => Guid.Parse("2af7fb4d-c781-4e54-a699-d79352d4a997");
    public override string Description => "Private Mediathek und Wiedergaben direkt mit COMO verbinden.";
    public IEnumerable<PluginPageInfo> GetPages() => [
        new() { Name = "como", EmbeddedResourcePath = "Como.Jellyfin.Web.como.html" },
        new() { Name = "como.js", EmbeddedResourcePath = "Como.Jellyfin.Web.como.js" }
    ];
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<SyncService>();
        services.AddHostedService(provider => provider.GetRequiredService<SyncService>());
    }
}
