namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IStartupRegistrationService
{
    /// <summary>Command-line flag the manager is started with from the Windows Run key.</summary>
    const string StartMinimizedArgument = "--minimized";

    bool IsRegistered();

    /// <summary>Adds or removes the current executable from the user's Windows startup programs.</summary>
    void Apply(bool startWithWindows);
}
