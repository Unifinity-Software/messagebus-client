using System.Text;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>
/// Central accounts: the machine that captured a sign-in seals it to the machines assigned since, and only an assigned
/// machine can open its copy. The service in between only ever stores sealed copies.
/// </summary>
public sealed class CentralAccountTests
{
    private const string Workspace = "ws_test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_holder_seals_the_sign_in_to_a_newly_assigned_machine_which_then_opens_it()
    {
        using var machine = new TestMachine();
        using var laptopKey = KeyPair.GenerateP256();
        using var runnerKey = KeyPair.GenerateP256();
        var keys = new[] { Info(laptopKey, "mch_laptop"), Info(runnerKey, "mch_runner") };
        var seals = new List<CentralAccountSeal>();
        var account = new CentralAccount
        {
            AccountId = "acc_1", Kind = AgentKind.ClaudeCode, Label = "Max 1", Credential = CentralCredentialKinds.OAuthToken, Version = 1,
            Machines = ["mch_laptop", "mch_runner"], Sealed = ["mch_laptop"], OwnerSubjectId = "microsoft:test", CreatedAt = machine.Time.GetUtcNow(),
        };
        var server = machine.Server;
        server.On(HttpMethod.Get, "/api/caller", _ => Json("""{"subjectId":"microsoft:test","permissions":[]}"""))
            .On(HttpMethod.Get, $"/api/w/{Workspace}/keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>(keys))
            .On(HttpMethod.Get, $"/api/w/{Workspace}/keys/grants", _ => Json("[]"))
            .On(HttpMethod.Get, $"/api/w/{Workspace}/accounts/seals", request =>
            {
                lock (seals) return FakeServer.Json<IReadOnlyList<CentralAccountSeal>>([.. seals.Where(s => request.Uri.Query.EndsWith(s.MachineId, StringComparison.Ordinal))]);
            })
            .On(HttpMethod.Put, $"/api/w/{Workspace}/accounts/acc_1/seals", request =>
            {
                var put = MessageBusJson.Deserialize<CentralAccountSealsRequest>(request.BodyText)!;
                lock (seals) seals.AddRange(put.Seals);
                return Json("{}");
            });
        var token = Encoding.UTF8.GetBytes("sk-ant-oat01-example-token-for-tests-only");
        using var http = new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };

        using (var laptop = Keys(machine, http, "mch_laptop", laptopKey))
        {
            var (first, _) = await laptop.SealCentralAsync("acc_1", 1, token, [], Ct);
            seals.AddRange(first);
            Assert.Equal(1, await laptop.SealPendingCentralAsync([account], await laptop.CentralSealsAsync(Ct), Ct));
        }

        var stored = Assert.Single(seals, s => s.MachineId == "mch_runner");
        Assert.DoesNotContain("sk-ant-oat01", stored.Sealed + MessageBusJson.Serialize(stored));
        using var runner = Keys(machine, http, "mch_runner", runnerKey);
        var mine = Assert.Single(await runner.CentralSealsAsync(Ct));
        Assert.Equal(token, await runner.OpenCentralAsync(mine, Ct));
        // A seal for another machine doesn't open here, even if the service hands it out.
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() =>
            runner.OpenCentralAsync(seals.Single(s => s.MachineId == "mch_laptop"), Ct));
    }

    private static MachineKeys Keys(TestMachine machine, HttpClient http, string machineId, KeyPair key) =>
        new(http, Workspace, machineId, machine.MbusFolder, TextWriter.Null, machine.Time, key.ExportPem);

    private static PublicKeyInfo Info(KeyPair key, string machineId) => new()
    {
        KeyId = ContractIds.New(ContractIds.EncryptionKey, DateTimeOffset.UnixEpoch.AddDays(machineId.Length)), Scope = KeyScope.Machine, Owner = machineId,
        Version = 1, Algorithm = key.Algorithm, PublicKey = key.PublicKey.ToBase64(), Fingerprint = key.PublicKey.Fingerprint, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static HttpResponseMessage Json(string json) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}
