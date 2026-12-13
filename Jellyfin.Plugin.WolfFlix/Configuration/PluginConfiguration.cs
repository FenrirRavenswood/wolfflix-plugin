using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.WolfFlix.Configuration;

/// <summary>Réglages de l'extension (saisis dans le tableau de bord, jamais dans le dépôt).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Clé API TMDB (v3), pour « À venir » et « Ce qui manque ».</summary>
    public string TmdbCle { get; set; } = string.Empty;

    /// <summary>Clé API SubDL, pour les sous-titres.</summary>
    public string SubdlCle { get; set; } = string.Empty;

    /// <summary>Clé API YouTube Data v3 (facultative), pour trouver plus de bandes-annonces VF.</summary>
    public string YoutubeCle { get; set; } = string.Empty;

    /// <summary>Clé API OMDb (facultative, gratuite) : notes IMDb / Rotten Tomatoes / Metacritic, récompenses.</summary>
    public string OmdbCle { get; set; } = string.Empty;

    /// <summary>Remettre automatiquement dans leurs sagas / cycles les titres que Jellyfin en sort.</summary>
    public bool GardienCollections { get; set; } = true;

    /// <summary>Bibliothèques de livres : un dossier avec un seul livre ET des sous-dossiers reste un dossier.</summary>
    public bool DossiersDeLivres { get; set; } = true;

    /// <summary>Fiches : anecdotes, répliques cultes et anecdotes des acteurs d'IMDb (en anglais, traduites).</summary>
    public bool ImdbAnecdotes { get; set; } = true;

    /// <summary>Fiches : anecdotes d'articles (Screen Rant, Mental Floss, Vulture, Cracked, Première, SensCritique).</summary>
    public bool ArticlesWeb { get; set; } = true;

    /// <summary>Votes IMDb minimum pour qu'une série entre dans le classement global.</summary>
    public int VotesMinSeries { get; set; } = 5000;

    /// <summary>Votes IMDb minimum pour qu'un film entre dans le classement global.</summary>
    public int VotesMinFilms { get; set; } = 25000;
}
