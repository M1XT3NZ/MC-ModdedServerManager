using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Application.Commands;

public static class CommandGuards
{
    public static OperationResult RequireServerProfile(ServerProfile? profile)
    {
        return profile is null
            ? OperationResult.Fail("Select a server profile first.")
            : OperationResult.Ok();
    }
}
