using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC_Modded_ServerManager.Infrastructure.Minecraft;

namespace MC_Modded_ServerManager.Presentation.ViewModels;

/// <summary>One line of the "How this server starts" card.</summary>
public sealed record LaunchInfoLine(string Label, string Text, bool IsWarning = false);

/// <summary>The "How this server starts" card: what kind of start the pack uses and what the manager does about it.</summary>
public sealed partial class MainViewModel
{
    public ObservableCollection<LaunchInfoLine> LaunchInfo { get; } = new();

    [ObservableProperty]
    private string _launchTitle = string.Empty;

    [ObservableProperty]
    private bool _hasRecordedLaunch;

    /// <summary>Forgets the recorded Java command: the next start runs the pack's start script again and records anew.</summary>
    [RelayCommand]
    private async Task RunSetupAgainAsync()
    {
        if (SelectedProfile is not { RecordedLaunch: not null } profile)
        {
            return;
        }

        await _profileRepository.UpdateAsync(profile, p => p.RecordedLaunch = null, CancellationToken.None);
        RefreshLaunchInfo();
        StatusMessage = $"The next start of {profile.ServerName} runs its start script again.";
    }

    private void RefreshLaunchInfo()
    {
        LaunchInfo.Clear();
        if (SelectedProfile is null)
        {
            LaunchTitle = string.Empty;
            return;
        }

        HasRecordedLaunch = SelectedProfile.RecordedLaunch is not null && SelectedProfile.UseStartupScript;
        if (SelectedProfile.RecordedLaunch is { } recorded && SelectedProfile.UseStartupScript)
        {
            LaunchTitle = "Java is started directly";
            LaunchInfo.Add(new LaunchInfoLine("How", $"With the Java command {recorded.Script} used on {recorded.RecordedAt.ToLocalTime():d MMM yyyy}. The script itself no longer runs."));
            LaunchInfo.Add(new LaunchInfoLine("Memory", "Passed to Java by the manager, from the memory below."));
            LaunchInfo.Add(new LaunchInfoLine("Restarts", "Only the manager restarts the server (Restart on crash, schedules)."));
            LaunchInfo.Add(new LaunchInfoLine("Again", "After a modpack update, or if the command stops working, the next start runs the script again and records the new command. \"Run setup again\" does that by hand."));
            return;
        }

        var analysis = LaunchAnalyzer.Analyze(SelectedProfile);
        LaunchTitle = analysis.Title;
        if (analysis.Script is { } setupScript && analysis.Direct is null && analysis.CanStart && analysis.Kind != LaunchKind.Jar)
        {
            LaunchInfo.Add(new LaunchInfoLine("First start", $"Runs {setupScript} so the pack can set itself up. Once the server is ready, the manager records the Java command the script used and starts Java directly from then on."));
        }
        if (analysis.Kind != LaunchKind.NoLaunchFiles || analysis.Install is not null)
        {
            LaunchInfo.Add(new LaunchInfoLine("Memory", analysis.Memory switch
            {
                MemorySource.Manager => "Passed to Java by the manager.",
                MemorySource.NotManaged => "Set inside the start script; the memory below is not used. Change it in the script.",
                _ => $"Written to {analysis.MemoryFile} before each start, from the memory below."
            }, analysis.Memory == MemorySource.NotManaged));

            LaunchInfo.Add(new LaunchInfoLine("Restarts", analysis.Restart switch
            {
                RestartBehavior.TurnedOff => "The script's own restart is turned off; the manager restarts the server (Restart on crash, schedules).",
                RestartBehavior.Always => "The script can restart Java by itself. Stop and Restart still work: the manager pauses the script first.",
                _ when analysis.Direct is not null => "The manager starts Java itself, so only the manager restarts it.",
                _ => "The script ends when the server stops; the manager restarts it."
            }));
        }

        if (analysis.Install is { } install)
        {
            LaunchInfo.Add(new LaunchInfoLine("First start", $"Runs {install.InstallerJar} first, because {install.Reason}. This downloads Minecraft and takes a few minutes."));
        }
        else if (analysis.DownloadsOnStart)
        {
            LaunchInfo.Add(new LaunchInfoLine("First start", "Downloads files (modloader, mods or Java) and needs internet. It can take several minutes."));
        }

        foreach (var question in analysis.Questions)
        {
            LaunchInfo.Add(new LaunchInfoLine("Asks", $"\"{question}\" Answer it in the console on the Dashboard while the server starts."));
        }

        foreach (var note in analysis.Notes)
        {
            LaunchInfo.Add(new LaunchInfoLine("Note", note));
        }

        foreach (var warning in analysis.Warnings)
        {
            LaunchInfo.Add(new LaunchInfoLine("Warning", warning, IsWarning: true));
        }
    }
}
