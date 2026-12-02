using System.Text.Json;

namespace NetZapret.Linux;

internal sealed class NftLease(string stateDirectory, string tableName = CapturePlan.TableName, string journal = "nft-owner")
{
    private readonly string _ownerFile = Path.Combine(stateDirectory, journal);

    public async Task EnsureFreeAsync(CancellationToken token)
    {
        if (await CurrentAsync(token) is not null)
            throw new InvalidOperationException($"Таблица nftables {tableName} уже существует.");
    }

    public Task ApplyAsync(CapturePlan plan, CancellationToken token) => ApplyAsync(plan.BuildBatch, token);

    public async Task EnsureAppliedAsync(Func<Guid, string> buildBatch, CancellationToken token)
    {
        var table = await CurrentAsync(token);
        if (table is not null)
        {
            if (!File.Exists(_ownerFile))
                throw new InvalidOperationException($"Таблица nftables {tableName} уже существует.");
            var owner = ReadOwner();
            EnsureOwned(owner, table.Value.Comment);
            return;
        }

        await CleanupAsync(token);
        await ApplyAsync(buildBatch, token);
    }

    private async Task ApplyAsync(Func<Guid, string> buildBatch, CancellationToken token)
    {
        var key = Guid.NewGuid();
        var batch = buildBatch(key);
        // The ownership token must survive an interruption after nft commits the batch.
        using (var temporary = new FileStream(_ownerFile + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(temporary, new OwnerState(key, NetworkScope.BootId(), NetworkScope.Namespace()));
            temporary.Flush(flushToDisk: true);
        }
        File.Move(_ownerFile + ".new", _ownerFile);
        await Command.RunAsync("nft", ["-f", "-"], token, batch);
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        if (!File.Exists(_ownerFile))
            return;

        var owner = ReadOwner();
        if (owner.Boot != NetworkScope.BootId())
        {
            File.Delete(_ownerFile);
            return;
        }
        if (owner.Namespace != NetworkScope.Namespace())
            throw new InvalidOperationException("Журнал nftables принадлежит другому сетевому пространству имён.");

        if (await CurrentAsync(token) is { } table)
        {
            EnsureOwned(owner, table.Comment);

            // Delete this instance rather than a table that could reuse the name.
            await Command.RunAsync("nft", ["delete", "table", "inet", "handle",
                table.Handle.ToString(System.Globalization.CultureInfo.InvariantCulture)], token);
        }

        File.Delete(_ownerFile);
    }

    private OwnerState ReadOwner()
    {
        var owner = JsonSerializer.Deserialize<OwnerState>(File.ReadAllText(_ownerFile))
            ?? throw new InvalidDataException("Пустой журнал nftables.");
        if (owner.Key == Guid.Empty || !Guid.TryParse(owner.Boot, out _))
            throw new InvalidDataException("Некорректный журнал nftables.");
        return owner;
    }

    private static void EnsureOwned(OwnerState owner, string? comment)
    {
        if (owner.Boot != NetworkScope.BootId() || owner.Namespace != NetworkScope.Namespace()
            || comment != CapturePlan.Owner(owner.Key))
            throw new InvalidOperationException("Таблица nftables принадлежит другому процессу. Она оставлена без изменений.");
    }

    private sealed record OwnerState(Guid Key, string Boot, string Namespace);

    private async Task<(long Handle, string? Comment)?> CurrentAsync(CancellationToken token)
    {
        var json = await Command.RunAsync("nft", ["-j", "-a", "list", "tables"], token);
        using var tables = JsonDocument.Parse(json);

        foreach (var value in tables.RootElement.GetProperty("nftables").EnumerateArray())
        {
            if (value.TryGetProperty("table", out var table)
                && table.GetProperty("family").GetString() == "inet"
                && table.GetProperty("name").GetString() == tableName)
                return (table.GetProperty("handle").GetInt64(),
                    table.TryGetProperty("comment", out var comment) ? comment.GetString() : null);
        }

        return null;
    }
}
