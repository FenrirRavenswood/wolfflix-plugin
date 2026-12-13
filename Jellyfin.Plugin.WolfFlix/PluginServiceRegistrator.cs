using Jellyfin.Plugin.WolfFlix.Services;
using Jellyfin.Plugin.WolfFlix.SousTitres;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.WolfFlix;

/// <summary>Services de l'extension.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<NotesImdb>();
        serviceCollection.AddSingleton<AnalyseSousTitres>();
        serviceCollection.AddSingleton<PistesAudio>();
        serviceCollection.AddSingleton<ModificationFichiers>();
        serviceCollection.AddSingleton<Avis>();
        serviceCollection.AddSingleton<AVenir>();
        serviceCollection.AddSingleton<Suggestions>();
        serviceCollection.AddSingleton<Sante>();
        serviceCollection.AddSingleton<Suivi>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Suivi>());
        serviceCollection.AddSingleton<GardienCollections>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<GardienCollections>());
        serviceCollection.AddSingleton<Traduction>();
        serviceCollection.AddSingleton<Allocine>();
        serviceCollection.AddSingleton<Fiches>();
        serviceCollection.AddSingleton<WikiDoublage>();
        serviceCollection.AddSingleton<SourcesExternes>();
        serviceCollection.AddSingleton<Preparation>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Preparation>());
        serviceCollection.AddSingleton<Generiques>();
        serviceCollection.AddSingleton<IMediaSegmentProvider, FournisseurSegments>();
        serviceCollection.AddSingleton<Journal>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Journal>());

        // Sources de sous-titres gratuites (visibles dans « Rechercher des sous-titres » et le téléchargement auto)
        serviceCollection.AddSingleton<ISubtitleProvider, SourceSubdl>();
        serviceCollection.AddSingleton<ISubtitleProvider, SourcePodnapisi>();
    }
}
