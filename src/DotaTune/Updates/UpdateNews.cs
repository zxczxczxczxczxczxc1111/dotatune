using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DotaTune.Core.Diagnostics;
using DotaTune.Core.Effects;
using DotaTune.Core.Pack;
using DotaTune.Core.Platform;
using DotaTune.Core.Settings;
using DotaTune.Resources;
using DotaTune.ViewModels;

namespace DotaTune.Updates;

/// <summary>
/// The first start of a newer version: a card over the window with the release notes and, when a
/// pack is installed, an offer to build it again with what it holds. All members are for the UI thread.
/// </summary>
public sealed partial class UpdateNews : ObservableObject
{
    private readonly AppPaths _paths;
    private readonly SettingsStore _settings;
    private readonly PackService _packs;
    private readonly FileLog _log;
    private readonly Func<InstallRefusal?> _rebuild;

    /// <param name="rebuild">Builds the installed pack again, see <see cref="AppServices.RebuildInstalledPack"/>.</param>
    internal UpdateNews(AppPaths paths, SettingsStore settings, PackService packs, FileLog log, Func<InstallRefusal?> rebuild)
    {
        _paths = paths;
        _settings = settings;
        _packs = packs;
        _log = log;
        _rebuild = rebuild;
    }

    [ObservableProperty]
    private bool _isOpen;

    public string Title => string.Format(CultureInfo.CurrentCulture, Strings.NewsTitleFormat, AppServices.AppVersion);

    public IReadOnlyList<NoteLine> Notes { get; private set; } = [];

    public bool HasNotes => Notes.Count > 0;

    /// <summary>A pack of an earlier version is in the game and not built again yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRebuild), nameof(ShowClose))]
    [NotifyCanExecuteChangedFor(nameof(RebuildCommand))]
    private bool _packIsOld;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRebuild), nameof(ShowClose))]
    [NotifyCanExecuteChangedFor(nameof(RebuildCommand))]
    private bool _isRebuilding;

    [ObservableProperty]
    private string? _packNote;

    public bool ShowRebuild => PackIsOld && !IsRebuilding;

    public bool ShowClose => !PackIsOld && !IsRebuilding;

    /// <summary>
    /// At start, before any page reads the settings. Opens the card on the first start of a newer
    /// version, also after a version before 0.3.0, which kept no number. A pack to rebuild keeps
    /// the previous version on record so closing the card postpones the offer to the next start.
    /// "Every effect group" is written out as the list of today's groups, so a group a later
    /// version adds stays off until the player turns it on.
    /// </summary>
    public void Detect()
    {
        bool earlierRun = File.Exists(_paths.SettingsFile) || File.Exists(_paths.InstallStateFile);
        if (!_settings.TryLoad(out AppSettings settings))
        {
            // A file this version cannot read stays as it is; the pages fall back to defaults.
            return;
        }

        string current = AppServices.AppVersion;
        bool updated = settings.LastVersion is { } last ? IsOlder(last, current) : earlierRun;
        InstallState? pack = null;
        bool packStateReadable = true;
        if (updated)
        {
            try
            {
                pack = _packs.Current;
            }
            catch (InvalidDataException)
            {
                // The game page reports the unreadable record. Keep the offer pending in case it is recovered.
                packStateReadable = false;
            }
        }

        // After "Later", the player may have built the pack from a page instead of this card.
        bool alreadyRebuilt = pack is not null && IsCurrentPack(pack, current);
        PackIsOld = pack is not null && !alreadyRebuilt;
        SaveSettings(settings, packStateReadable && !PackIsOld);

        if (!updated || alreadyRebuilt)
        {
            return;
        }

        Notes = ReleaseNotes.For(current);
        OnPropertyChanged(nameof(Notes));
        OnPropertyChanged(nameof(HasNotes));
        PackNote = PackIsOld ? Strings.NewsPackOld : null;
        IsOpen = HasNotes || PackIsOld;
        _log.Info($"Update news from {settings.LastVersion ?? "a version before 0.3.0"} to {current}: " +
            $"{Notes.Count} note lines, {(PackIsOld ? "a pack to rebuild" : "no pack to rebuild")}");
    }

    private bool IsCurrentPack(InstallState pack, string current)
    {
        try
        {
            PackMarker? marker = PackBuilder.ReadMarker(pack.PakPath);
            return marker is { App: PackBuilder.AppName, Version: { } version }
                && string.Equals(marker.GameBuild, pack.GameBuild, StringComparison.Ordinal)
                && (string.Equals(version, current, StringComparison.Ordinal) || IsOlder(current, version));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            // The install record can still rebuild a pack whose file is gone or unreadable.
            _log.Warning($"Could not read the installed pack's version: {ex.Message}");
            return false;
        }
    }

    private void SaveSettings(AppSettings settings, bool confirmVersion)
    {
        string current = AppServices.AppVersion;
        // Do not lower the recorded version when an older build runs from the sources.
        string? record = confirmVersion && (settings.LastVersion is not { } last || !IsOlder(current, last))
            ? current : settings.LastVersion;
        if (string.Equals(settings.LastVersion, record, StringComparison.Ordinal) && settings.EffectGroups is not null)
        {
            return;
        }

        try
        {
            _settings.Save(settings with { LastVersion = record, EffectGroups = settings.EffectGroups ?? EffectRules.All });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Could not record the version or effect groups in the settings", ex);
        }
    }

    /// <summary>True when <paramref name="last"/> is an earlier version than <paramref name="current"/>; a number that does not parse is not.</summary>
    internal static bool IsOlder(string last, string current) =>
        Version.TryParse(Numbers(last), out Version? before) && Version.TryParse(Numbers(current), out Version? now) && before < now;

    private static string Numbers(string version) => version.Split('-', '+')[0];

    [RelayCommand(CanExecute = nameof(CanRebuild))]
    private async Task RebuildAsync()
    {
        if (!CanRebuild)
        {
            return;
        }

        IsRebuilding = true;
        PackNote = Strings.NewsRebuilding;
        try
        {
            InstallRefusal? refusal = await Task.Run(_rebuild);
            if (refusal is null || (refusal == InstallRefusal.NothingToDo && _packs.Current is null))
            {
                PackIsOld = false;
                PackNote = refusal is null ? Strings.NewsRebuilt : null;
                // The rebuild runs in the background. Keep preferences changed since Detect.
                if (_settings.TryLoad(out AppSettings settings))
                {
                    SaveSettings(settings, confirmVersion: true);
                }
            }
            else
            {
                PackNote = GameStateViewModel.RefusalText(refusal) ?? Strings.NewsRebuildRefused;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            _log.Error("Pack rebuild after the update failed", ex);
            PackNote = string.Format(CultureInfo.CurrentCulture, Strings.PackErrorFormat, ex.Message);
        }
        finally
        {
            IsRebuilding = false;
        }
    }

    private bool CanRebuild => PackIsOld && !IsRebuilding;
}
