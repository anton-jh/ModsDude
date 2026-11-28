namespace ModsDude.Server.Persistence.Accounts;

public interface IUnconfirmedAccountPruner
{
    Task<UnconfirmedAccountPruneResult> PruneAsync(CancellationToken cancellationToken);
}

/// <param name="Skipped">Due, but left alone this run: confirmed meanwhile, changed concurrently or refused.</param>
public sealed record UnconfirmedAccountPruneResult(int Pruned, int Skipped);
