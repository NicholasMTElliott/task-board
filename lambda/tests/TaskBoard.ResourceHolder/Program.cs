using Npgsql;
using TaskBoard.Board.Resources;

// Usage (all through the environment, so no password shows in a process list):
//   HOLDER_CONN     connection string of the scratch database
//   HOLDER_PROJECT  project id of the card
//   HOLDER_CARD     card id (the card must hold a live claim with HOLDER_TOKEN)
//   HOLDER_TOKEN    the claim token
//   HOLDER_HOST     host name for host-scoped resources
//   HOLDER_NAMES    comma separated resource names, taken together
//   HOLDER_TTL_MS   lease length
//   HOLDER_RENEW_MS renewal period (0 = never renew)
// Prints WAITING while the resources are full, ACQUIRED <ids> once taken, and then renews until killed.
static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name + " is not set");

var names = Env("HOLDER_NAMES").Split(',', StringSplitOptions.RemoveEmptyEntries);
var ttl = TimeSpan.FromMilliseconds(int.Parse(Env("HOLDER_TTL_MS")));
var renew = int.Parse(Env("HOLDER_RENEW_MS"));
var owner = new LeaseOwner(Env("HOLDER_PROJECT"), long.Parse(Env("HOLDER_CARD")), Env("HOLDER_TOKEN"), null, Env("HOLDER_HOST"));

await using var ds = NpgsqlDataSource.Create(Env("HOLDER_CONN"));
var store = new PgResourceStore(ds);

AcquireResult taken;
Console.Out.WriteLine("WAITING");
Console.Out.Flush();
while (true)
{
    taken = await store.TryAcquireAsync(names, owner, ttl, CancellationToken.None);
    if (taken.Acquired) break;
    await Task.Delay(100);
}

Console.Out.WriteLine("ACQUIRED " + string.Join(",", taken.LeaseIds));
Console.Out.Flush();

while (true)
{
    if (renew > 0) await store.RenewAsync(taken.LeaseIds, ttl, CancellationToken.None);
    await Task.Delay(renew > 0 ? renew : 1000);
}
