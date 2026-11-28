using System.Net.Http.Json;
using System.Security.Cryptography;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;

namespace MessageBus.Mcp;

// Central agent accounts (docs/protocol.md, "Central agent accounts"): credentials the service keeps only sealed to
// machines' device keys. This machine opens its own seals, seals a credential to assigned machines that lack it, and
// seals a refreshed credential to every assigned machine as a new version.
public sealed partial class MachineKeys
{
    /// <summary>This machine's id, as the service knows it.</summary>
    public string? MachineId => machineId;

    /// <summary>The central accounts the caller can see.</summary>
    public async Task<IReadOnlyList<CentralAccount>> CentralAccountsAsync(CancellationToken ct) =>
        await GetAsync<IReadOnlyList<CentralAccount>>(Route("accounts"), ct) ?? [];

    /// <summary>This machine's seals of the accounts' current versions.</summary>
    public async Task<IReadOnlyList<CentralAccountSeal>> CentralSealsAsync(CancellationToken ct)
    {
        if (machineId is null) return [];
        return await GetAsync<IReadOnlyList<CentralAccountSeal>>(Route($"accounts/seals?machineId={Uri.EscapeDataString(machineId)}"), ct) ?? [];
    }

    /// <summary>Opens one of this machine's seals. Clear the bytes after use.</summary>
    /// <exception cref="CryptographicException">The seal isn't signed by a machine the service lists, or doesn't open here.</exception>
    public async Task<byte[]> OpenCentralAsync(CentralAccountSeal seal, CancellationToken ct)
    {
        await StartAsync(ct);
        if (seal.MachineId != machineId) throw new CryptographicException("That seal is for another machine.");
        var signer = _directory.Find(seal.SigningKeyId);
        if (signer is null)
        {
            await RefreshDirectoryAsync(ct);
            signer = _directory.Find(seal.SigningKeyId) ?? throw new CryptographicException($"The machine that sealed account {seal.AccountId} has no key the service lists.");
        }
        return AccountSealCrypto.Open(seal, workspaceId, signer, Ring);
    }

    /// <summary>Seals <paramref name="credential"/> for each of <paramref name="machines"/> that has a device key, this one included.</summary>
    /// <returns>The seals, and the machines that have no key yet (they get one when a holder next looks).</returns>
    public async Task<(IReadOnlyList<CentralAccountSeal> Seals, IReadOnlyList<string> NoKey)> SealCentralAsync(string accountId, int version,
        ReadOnlyMemory<byte> credential, IEnumerable<string> machines, CancellationToken ct)
    {
        await StartAsync(ct);
        if (_machineKey is null || _machineKeyInfo is null || machineId is null)
            throw McpToolException.Forbidden("This computer has no device key. Run mbus login first.");
        await RefreshDirectoryAsync(ct);
        var seals = new List<CentralAccountSeal>();
        var noKey = new List<string>();
        foreach (var target in machines.Append(machineId).Distinct(StringComparer.Ordinal))
        {
            if (_directory.Current(KeyScope.Machine, target) is not { } key) { noKey.Add(target); continue; }
            seals.Add(AccountSealCrypto.Seal(workspaceId, accountId, version, credential.Span, key, _machineKeyInfo, _machineKey));
        }
        return (seals, noKey);
    }

    /// <summary>Adds a central account whose credential was captured on this machine.</summary>
    public async Task<CentralAccount> CreateCentralAsync(AgentKind kind, string label, string credentialKind, bool exclusive, string? accountKey,
        ReadOnlyMemory<byte> credential, IReadOnlyList<string> machines, CancellationToken ct)
    {
        var (seals, _) = await SealCentralAsync("", 1, credential, machines, ct);
        var request = new CreateCentralAccountRequest
        {
            Kind = kind, Label = label, Credential = credentialKind, Exclusive = exclusive, AccountKey = accountKey,
            Machines = machines.Append(machineId!).Distinct(StringComparer.Ordinal).ToList(), Seals = seals,
        };
        using var response = await http.PostAsync(Route("accounts"),
            JsonContent.Create(request, MessageBusJson.Options.GetTypeInfo(typeof(CreateCentralAccountRequest))), ct);
        await EnsureAsync(response, "add the account", ct);
        return MessageBusJson.Deserialize<CentralAccount>(await response.Content.ReadAsStringAsync(ct))!;
    }

    /// <summary>Sends seals of <paramref name="version"/>: the missing ones of the current version, or a new version for every assigned machine.</summary>
    public async Task PutCentralSealsAsync(string accountId, int version, IReadOnlyList<CentralAccountSeal> seals, CancellationToken ct)
    {
        var request = new CentralAccountSealsRequest { Version = version, Seals = seals };
        using var response = await http.PutAsync(Route($"accounts/{Uri.EscapeDataString(accountId)}/seals"),
            JsonContent.Create(request, MessageBusJson.Options.GetTypeInfo(typeof(CentralAccountSealsRequest))), ct);
        await EnsureAsync(response, "store the account's seals", ct);
    }

    /// <summary>Takes an exclusive account for one run; null while another run has it.</summary>
    public async Task<CentralAccountLease?> LeaseCentralAsync(string accountId, CancellationToken ct)
    {
        using var response = await http.PostAsync(Route($"accounts/{Uri.EscapeDataString(accountId)}/lease"), content: null, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) return null;
        await EnsureAsync(response, "take the account for this run", ct);
        return MessageBusJson.Deserialize<CentralAccountLease>(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Gives back a lease from <see cref="LeaseCentralAsync"/>.</summary>
    public async Task ReleaseCentralAsync(string accountId, string leaseId, CancellationToken ct)
    {
        using var response = await http.DeleteAsync(Route($"accounts/{Uri.EscapeDataString(accountId)}/lease/{Uri.EscapeDataString(leaseId)}"), ct);
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound) await EnsureAsync(response, "give the account back", ct);
    }

    /// <summary>
    /// For each account this machine holds, seals the credential to assigned machines that don't have the current version
    /// yet (a machine assigned on the dashboard since). Returns how many seals were added.
    /// </summary>
    public async Task<int> SealPendingCentralAsync(IReadOnlyList<CentralAccount> accounts, IReadOnlyList<CentralAccountSeal> mine, CancellationToken ct)
    {
        var added = 0;
        foreach (var account in accounts)
        {
            var missing = account.Machines.Except(account.Sealed, StringComparer.Ordinal).Where(m => m != machineId).ToList();
            if (missing.Count == 0) continue;
            if (mine.FirstOrDefault(s => s.AccountId == account.AccountId && s.Version == account.Version) is not { } seal) continue;
            byte[]? credential = null;
            try
            {
                credential = await OpenCentralAsync(seal, ct);
                var (seals, _) = await SealCentralAsync(account.AccountId, account.Version, credential, missing, ct);
                var forMissing = seals.Where(s => missing.Contains(s.MachineId, StringComparer.Ordinal)).ToList();
                if (forMissing.Count == 0) continue;
                await PutCentralSealsAsync(account.AccountId, account.Version, forMissing, ct);
                added += forMissing.Count;
            }
            catch (Exception e) when (e is CryptographicException or McpToolException or HttpRequestException)
            {
                await log.WriteLineAsync($"mbus: couldn't share account {account.Label} with its new machines: {e.Message}");
            }
            finally
            {
                if (credential is not null) CryptographicOperations.ZeroMemory(credential);
            }
        }
        return added;
    }
}
