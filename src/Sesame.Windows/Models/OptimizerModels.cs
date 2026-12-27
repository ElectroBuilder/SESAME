using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Sesame.Services.GameOptimizer;

namespace Sesame.Models;

public sealed class OptimizerGame : INotifyPropertyChanged
{
    private bool _selected = true;
    private bool _optimizeLocked;
    private string _displayName = "";
    private string _status = "New";
    private string _artworkSource = "—";
    private string _emulatorName = "—";
    private string _target = "";
    private string _startDir = "";
    private string _launchOptions = "";
    private string _category = "";
    private int _fps;
    private object? _cover;
    private object? _coverWide;
    private string? _coverUrl;
    private uint _steamAppId;
    private bool _inSteam;
    private bool _hasArtwork;
    private string _note = "";

    public bool Selected
    {
        get => _selected;
        set
        {
            if (!CanSelect) value = false;
            Set(ref _selected, value);
        }
    }

    /// <summary>Frozen for Optimize — cannot be selected and is never rewritten.</summary>
    public bool OptimizeLocked
    {
        get => _optimizeLocked;
        set
        {
            if (_optimizeLocked == value) return;
            _optimizeLocked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OptimizeLocked)));
            if (value) Selected = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSelect)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LockGlyph)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LibraryStatus)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanInclude)));
        }
    }

    public bool NeedsSystem => SystemId == Services.RomScan.Review;
    public bool CanSelect => !_optimizeLocked && !NeedsSystem;
    public bool CanInclude => Ready;
    public string CoverCode => NeedsSystem ? "?" : SystemId.Length is > 0 and <= 4
        ? SystemId.ToUpperInvariant() : string.Concat(SystemName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0])).Take(3));
    public bool Ready => CanSelect && (UseRecomp || (!string.IsNullOrWhiteSpace(Target) &&
        (!HasLaunchChoices || !string.IsNullOrEmpty(ChosenLaunch))));
    public string RecompId { get; set; } = "";
    public PortProfile? Generated { get; set; }
    public bool NativeUpgrade { get; set; }
    public bool HasRecomp => NativeRecomp.Match(this) != null;
    private bool? _preferNative;
    public bool? PreferNative
    {
        get => _preferNative;
        set => Set(ref _preferNative, value);
    }
    public bool UseRecomp => HasRecomp && (PreferNative ?? !LaunchLocked);
    public bool AutoGamepads { get; set; } = true;
    public bool ManageGamepads => SteamCompat.IsManualLinuxCandidate(this) ||
        IsRom && (UseRecomp || !LaunchLocked && SystemId != "wii" &&
            (IsRetroArch || (SystemId == "gc" && DolphinInput.IsBound(this)) ||
             !string.IsNullOrWhiteSpace(Target) && SystemId is "ps1" or "ps2" or "ps3" or "psp" or "xbox" or "dc" or "saturn"));
    internal string? VerifiedLinuxExecutable { get; set; }
    public string LaunchLabel => UseRecomp ? "Native recomp" : EmulatorName;
    public bool NeedsReview => !OptimizeLocked && (!Ready || Duplicate);
    public bool Duplicate { get; set; }
    public string? LocalCoverPath { get; set; }
    public string? OriginalTitle { get; set; }
    public string LibraryStatus => OptimizeLocked ? "Locked" : NeedsSystem ? "Choose system" :
        Status == "External shortcut" ? "External shortcut" : Duplicate ? "Possible duplicate" :
        UseRecomp ? (InSteam ? "Native · in Steam" : "Native recomp") : string.IsNullOrWhiteSpace(Target) ? "No launcher" :
        !Ready ? "Choose launch" : InSteam ? "In Steam" : "Ready";

    public string LockGlyph => _optimizeLocked ? "\uE72E" : "\uE785";
    public string DisplayName { get => _displayName; set => Set(ref _displayName, value); }
    public string FileName { get; set; } = "";
    public string RomPath { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string SystemId { get; set; } = "";
    public string SystemName { get; set; } = "";
    public string Status { get => _status; set => Set(ref _status, value); }
    public string ArtworkSource { get => _artworkSource; set => Set(ref _artworkSource, value); }
    public string EmulatorName { get => _emulatorName; set => Set(ref _emulatorName, value); }
    public string Target { get => _target; set => Set(ref _target, value); }
    public string StartDir { get => _startDir; set => Set(ref _startDir, value); }
    public string LaunchOptions { get => _launchOptions; set => Set(ref _launchOptions, value); }
    public string Category { get => _category; set => Set(ref _category, value); }
    public int Fps { get => _fps; set => Set(ref _fps, value); }
    public object? Cover { get => _cover; set => Set(ref _cover, value); }
    public object? CoverWide { get => _coverWide; set => Set(ref _coverWide, value); }
    public string? CoverUrl { get => _coverUrl; set => Set(ref _coverUrl, value); }
    public uint SteamAppId { get => _steamAppId; set => Set(ref _steamAppId, value); }
    public bool InSteam { get => _inSteam; set => Set(ref _inSteam, value); }
    public bool HasArtwork { get => _hasArtwork; set => Set(ref _hasArtwork, value); }
    public string Note { get => _note; set => Set(ref _note, value); }
    public string SearchQuery { get; set; } = "";
    public string CorePath { get; set; } = "";
    public bool IsRetroArch { get; set; }
    public string RetroArchCoreName { get; set; } = "";
    public bool IsRomHack { get; set; }
    public bool IsTranslation { get; set; }
    public bool LaunchLocked { get; set; }
    public bool IsManual { get; set; }
    public string ManualId { get; set; } = "";
    public ShortcutKind ShortcutKind { get; set; } = ShortcutKind.Rom;
    public bool IsRom => ShortcutKind == ShortcutKind.Rom;
    public List<LaunchChoice> LaunchChoices { get; set; } = new();
    private string _chosenLaunch = "";
    public string ChosenLaunch { get => _chosenLaunch; set => Set(ref _chosenLaunch, value); }
    public bool HasLaunchChoices => LaunchChoices.Count > 1;
    public int? SteamGridDbId { get; set; }
    public string? SelectedGridUrl { get; set; }
    public string? SelectedWideUrl { get; set; }
    public string? SelectedHeroUrl { get; set; }
    public string? SelectedLogoUrl { get; set; }
    public string? SelectedIconUrl { get; set; }
    public byte[]? GridBytes { get; set; }
    public byte[]? WideBytes { get; set; }
    public byte[]? HeroBytes { get; set; }
    public byte[]? LogoBytes { get; set; }
    public byte[]? IconBytes { get; set; }
    public object? Hero { get; set; }
    public object? Logo { get; set; }
    public object? Icon { get; set; }
    public List<ArtworkChoice> ArtworkChoices { get; } = new();
    public string KindText => ShortcutKind switch
    {
        ShortcutKind.App => "App",
        ShortcutKind.Rom => "Rom",
        _ => "Game"
    };

    public string TagsText
    {
        get
        {
            if (ShortcutKind == ShortcutKind.App) return "—";
            if (ShortcutKind == ShortcutKind.Hydra) return "Hydra";
            if (ShortcutKind == ShortcutKind.Game) return IsManual ? "Manual" : "—";
            var tags = new List<string>();
            if (IsRomHack) tags.Add("Hack");
            if (IsTranslation) tags.Add("Translation");
            return tags.Count == 0 ? "—" : string.Join(", ", tags);
        }
    }

    public string SteamText => InSteam ? "yes" : "no";
    public string ArtworkText => HasArtwork ? ArtworkSource : "missing";
    public string FpsText => UseRecomp ? "Display" : Fps > 0 ? Fps + " fps" : "—";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name is nameof(InSteam) or nameof(Status) or nameof(Target) or nameof(ChosenLaunch) or nameof(PreferNative))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LibraryStatus)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanInclude)));
        }
        if (name is nameof(InSteam))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SteamText)));
        if (name is nameof(HasArtwork) or nameof(ArtworkSource))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArtworkText)));
        if (name is nameof(PreferNative) or nameof(EmulatorName))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LaunchLabel)));
        if (name is nameof(Fps) or nameof(PreferNative))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FpsText)));
    }
}

public enum ShortcutKind
{
    Rom,
    Hydra,
    App,
    Game
}

public sealed class LaunchChoice
{
    public string Exe { get; set; } = "";
    public string StartDir { get; set; } = "";
    public string Options { get; set; } = "";
    public string RomPath { get; set; } = "";
    public string Key => KeyOf(Exe, Options);
    public string Label
    {
        get
        {
            var path = (RomPath.Length > 0 ? RomPath : Exe).Trim('"');
            var name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)) name = path;
            var opts = Options.Trim();
            if (opts.Length > 48) opts = opts[..45] + "…";
            return string.IsNullOrEmpty(opts) ? name : name + "  ·  " + opts;
        }
    }

    public static string KeyOf(string exe, string options) =>
        ((exe ?? "").Trim() + "|" + (options ?? "").Trim()).ToLowerInvariant();
}

public sealed class ArtworkChoice : INotifyPropertyChanged
{
    private object? _preview;
    public string Url { get; set; } = "";
    public string ThumbUrl { get; set; } = "";
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "cover";
    public string Author { get; set; } = "";
    public string Style { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public double ThumbW => Kind switch
    {
        "hero" => 168,
        "wide" => 148,
        "logo" => 120,
        "icon" => 64,
        _ => 76
    };
    public double ThumbH => Kind switch
    {
        "hero" => 54,
        "wide" => 70,
        "logo" => 48,
        "icon" => 64,
        _ => 114
    };
    public object? Preview
    {
        get => _preview;
        set
        {
            if (Equals(_preview, value)) return;
            _preview = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preview)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ArtworkPack
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public ArtworkChoice? Cover { get; set; }
    public ArtworkChoice? Wide { get; set; }
    public ArtworkChoice? Hero { get; set; }
    public ArtworkChoice? Logo { get; set; }
    public ArtworkChoice? Icon { get; set; }

    public IEnumerable<ArtworkChoice> Pieces
    {
        get
        {
            if (Cover is not null) yield return Cover;
            if (Wide is not null) yield return Wide;
            if (Hero is not null) yield return Hero;
            if (Logo is not null) yield return Logo;
            if (Icon is not null) yield return Icon;
        }
    }

    public int PieceCount => Pieces.Count();
}

public sealed class EmulatorTarget
{
    public string Id { get; init; } = "";
    public string Name { get; set; } = "";
    public string Exe { get; init; } = "";
    public string StartDir { get; init; } = "";
    public string LaunchOptions { get; init; } = "";
    public bool IsRetroArch { get; set; }
    public string CorePath { get; init; } = "";
    public string CoreName { get; set; } = "";
}

public sealed class OptimizeProgress
{
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public double Percent { get; set; }
    public bool Indeterminate { get; set; }
    public int Current { get; set; }
    public int Total { get; set; }
}

public sealed class OptimizeReport
{
    public int Applied { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public int ArtworkWritten { get; set; }
    public int ArtworkKept { get; set; }
    public string Summary { get; set; } = "";
    public List<string> Errors { get; } = new();
}
