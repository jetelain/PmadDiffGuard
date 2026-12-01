namespace Pmad.DiffGuard.Configuration;

public interface IDiffGuardConfigLoader
{
    DiffGuardPolicy LoadPolicy(string? repoRoot = null, string? customRepoConfigPath = null);
}

