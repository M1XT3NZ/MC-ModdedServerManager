using System.Windows.Input;

namespace MC_Modded_ServerManager.Presentation.ViewModels;

/// <summary>One item of the dashboard's setup checklist.</summary>
public sealed record SetupStep(
    string Title,
    string Detail,
    bool IsDone,
    bool IsOptional,
    string ActionText,
    ICommand? Command,
    object? CommandParameter = null)
{
    public bool ShowAction => !IsDone && Command is not null;
    public string Badge => IsDone ? "Done" : IsOptional ? "Recommended" : "To do";
}
