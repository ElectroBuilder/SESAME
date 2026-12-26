using Sesame.Models;

namespace Sesame.Services;

public sealed record PackPlacement(string Destination, PackActivationState State, string Message,
    IReadOnlyList<OwnedFileUploadPlan> Files)
{
    public static bool Supported(string system, string? titleId, PackHit hit) =>
        !hit.IsRomHack && hit.Section != "Saves" && (DiscPackRouting.IsDiscSystem(system) ||
        (SwitchModLayout.IsSwitch(system) && SwitchModLayout.ValidProgramId(titleId)));

    public static PackPlacement Prepare(PackHit hit, StoreGame game, AppCatalog catalog, string file)
    {
        var system = PackStore.ResolveSystem(hit, catalog, game);
        if (!Supported(system, game.TitleId, hit))
            throw new InvalidOperationException("Choose a supported game before installing this download.");
        var jobs = new List<PackPayloadSource>();
        var status = PackActivationState.Active;
        var message = "Switch mod · close the emulator before installing.";
        string target;
        if (SwitchModLayout.IsSwitch(system))
        {
            target = DeckClient.Combine(catalog.EdenMods, game.TitleId!);
            foreach (var job in SwitchModLayout.Prepare(file, game.TitleId!, hit.Title))
                jobs.Add(new(job.LocalFolder, FileWorkspace.Child(target, job.FolderName), true));
            if (jobs.Count == 1) target = jobs[0].RemoteDir;
        }
        else
        {
            var id = DiscPackRouting.ResolveGameId(system, null, game, hit, catalog);
            var route = DiscPackRouting.Plan(hit, system, id);
            var payload = PackStore.PrepareUploadFolder(file);
            route = DiscPackRouting.ValidatePreparedLayout(route, payload, hit.Title);
            payload = route.PreparedPayload ?? payload;
            target = route.Destination;
            message = route.Message;
            status = route.State;
            jobs.Add(new(payload, target, Directory.Exists(payload)));
        }
        var files = PackOwnershipPlanner.Build(jobs);
        if (status is not (PackActivationState.Active or PackActivationState.Staged) ||
            !SettingsGuide.ValidFolder(target, false) || files.Count == 0 ||
            files.Any(f => !SettingsGuide.ValidFolder(f.RemotePath, false) ||
                !f.RemotePath.StartsWith(target.TrimEnd('/') + "/", StringComparison.Ordinal)))
            throw new InvalidDataException("This pack has no verified destination.");
        return new(target, status, message, files);
    }

    public void Install(DeckClient client, IProgress<string> progress)
    {
        var profile = client.ActiveProfile ?? throw new IOException("Connect to the Deck first.");
        var occupied = Files.FirstOrDefault(f => client.Exists(f.RemotePath));
        if (occupied.RemotePath != null)
            throw new IOException("Existing file kept. Installation stopped before copying " + occupied.RemotePath);
        var copied = new List<string>();
        try
        {
            foreach (var file in Files)
            {
                if (client.ActiveProfile != profile) throw new IOException("Session changed.");
                progress.Report($"Copying {copied.Count + 1} of {Files.Count} · {file.RemoteName}");
                client.ImportGameFile(file.LocalPath, file.RemotePath);
                copied.Add(file.RemotePath);
            }
        }
        catch (Exception ex) when (copied.Count > 0)
        {
            throw new IOException($"Transfer stopped after {copied.Count} files. Check {Destination}. " + ex.Message, ex);
        }
    }
}
