using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>
/// One key per workspace (docs/security-model.md): on a service that answers <c>GET keys/grants/missing</c>, a role target is
/// sealed to the workspace key, a machine that holds it gives it to the machines that lack it, and replaces it signed with
/// the current version, which every computer that trusts that version accepts.
/// </summary>
public sealed class WorkspaceKeyHolderTests
{
    private const string Ws = "ws_test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_role_target_uses_the_workspace_key_and_a_holder_grants_it_to_a_machine_that_lacks_it_only_on_a_service_that_allows_it(bool holders)
    {
        using var machine = new TestMachine();
        using var admin = KeyPair.GenerateP256();
        using var holder = KeyPair.GenerateP256();
        using var newcomer = KeyPair.GenerateP256();
        using var workspace = KeyPair.GenerateP256();
        using var role = KeyPair.GenerateP256();
        var adminKey = Key(admin, "ek_admin", KeyScope.Machine, "mch_admin");
        var holderKey = Key(holder, "ek_holder", KeyScope.Machine, "mch_holder");
        var newcomerKey = Key(newcomer, "ek_newcomer", KeyScope.Machine, "mch_new");
        var v1 = Key(workspace, "ek_ws1", KeyScope.Workspace, null);
        var roleKey = Key(role, "ek_role", KeyScope.Role, "developer");
        var held = GrantCrypto.Create(Ws, v1, workspace, holderKey, adminKey, admin, "person_admin", Now);
        var posted = new List<KeyGrant>();
        using var http = Serve(machine, [adminKey, holderKey, newcomerKey, v1, roleKey], [held], posted,
            missing: holders ? [("mch_new", "ek_newcomer")] : null,
            rotation: query => query.Contains("scope=role") ? new() { Scope = KeyScope.Role, Owner = "developer", Key = roleKey }
                : new() { Scope = KeyScope.Workspace, Key = v1, Holders = ["mch_holder", "mch_new"] });
        using var keys = new MachineKeys(http, Ws, "mch_holder", machine.Home, TextWriter.Null, machine.Time, holder.ExportPem);

        var recipient = await keys.RecipientAsync(new RoleTarget { Role = "developer" }, Ct);

        Assert.Equal(holders ? v1.KeyId : roleKey.KeyId, recipient.KeyId);
        if (!holders)
        {
            Assert.Empty(posted);
            return;
        }
        var given = Assert.Single(posted, g => g.MachineId == "mch_new");
        Assert.Equal(KeyDirectory.WorkspaceOwner, given.Role);
        using var ring = new KeyRing().Add(newcomerKey.KeyId, KeyPair.FromPem(newcomer.ExportPem()));
        using var opened = GrantCrypto.Open(given, Ws, v1, holderKey, ring);
        Assert.Equal(v1.Fingerprint, opened.PublicKey.Fingerprint);
    }

    [Fact]
    public async Task A_holder_replaces_the_workspace_key_signed_with_the_current_one_after_a_machine_was_removed()
    {
        using var machine = new TestMachine();
        using var admin = KeyPair.GenerateP256();
        using var holder = KeyPair.GenerateP256();
        using var workspace = KeyPair.GenerateP256();
        var adminKey = Key(admin, "ek_admin", KeyScope.Machine, "mch_admin");
        var holderKey = Key(holder, "ek_holder", KeyScope.Machine, "mch_holder");
        var v1 = Key(workspace, "ek_ws1", KeyScope.Workspace, null);
        var directory = new List<PublicKeyInfo> { adminKey, holderKey, v1 };
        var posted = new List<KeyGrant>();
        var revoked = new List<string>();
        PublishKeyRequest? published = null;
        using var http = Serve(machine, directory, [GrantCrypto.Create(Ws, v1, workspace, holderKey, adminKey, admin, "person_admin", Now)], posted,
            missing: [], rotation: _ => new()
            {
                Scope = KeyScope.Workspace, Key = v1, RotationNeeded = true, Holders = ["mch_holder"],
                MustLoseAccess = [new() { MachineId = "mch_gone", Reason = KeyAccessLoss.MachineRemoved }],
            });
        machine.Server.On(HttpMethod.Delete, "/api/w/ws_test/keys/grants/-/mch_gone", _ =>
        {
            revoked.Add("mch_gone");
            return Raw("{\"revoked\":1}");
        });
        machine.Server.On(HttpMethod.Post, "/api/w/ws_test/keys", request =>
        {
            published = MessageBusJson.Deserialize<PublishKeyRequest>(request.BodyText)!;
            var next = new PublicKeyInfo
            {
                KeyId = "ek_ws2", Scope = KeyScope.Workspace, Version = 2, Algorithm = KeyAlgorithms.P256, PublicKey = published.PublicKey,
                Fingerprint = Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(published.PublicKey))),
                SigningKeyId = published.SigningKeyId, Signature = published.Signature, CreatedAt = Now,
            };
            directory[2] = v1 with { RetiredAt = Now };
            directory.Add(next);
            return FakeServer.Json(next);
        });
        using var keys = new MachineKeys(http, Ws, "mch_holder", machine.Home, TextWriter.Null, machine.Time, holder.ExportPem);

        var recipient = await keys.RecipientAsync(new RoleTarget { Role = "developer" }, Ct);

        Assert.Equal(["mch_gone"], revoked);
        Assert.Equal(2, recipient.Version);
        Assert.Equal(v1.KeyId, published!.SigningKeyId);
        Assert.True(KeySignatures.Verify(recipient, Ws, v1));
        Assert.Contains(posted, g => g.MachineId == "mch_holder" && g.KeyVersion == 2);

        // Another computer that trusted version 1 accepts version 2 without asking; one that never saw a version it vouches for doesn't.
        var pins = new TrustedWorkspace();
        KeyTrust.Accept(pins, v1, null);
        var known = new KeyDirectory(directory);
        Assert.Equal(TrustStatus.Rotated, KeyTrust.Check(pins, recipient, known, Ws, null).Status);
        using var stranger = KeyPair.GenerateP256();
        var other = new TrustedWorkspace();
        KeyTrust.Accept(other, Key(stranger, "ek_ws0", KeyScope.Workspace, null), null);
        Assert.Equal(TrustStatus.Changed, KeyTrust.Check(other, recipient, known, Ws, null).Status);
    }

    private static HttpClient Serve(TestMachine machine, IReadOnlyList<PublicKeyInfo> keys, IReadOnlyList<KeyGrant> grants, List<KeyGrant> posted,
        IReadOnlyList<(string MachineId, string KeyId)>? missing, Func<string, KeyRotationState> rotation)
    {
        machine.Server.On(HttpMethod.Get, "/api/caller", _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"subjectId\":\"person_member\",\"permissions\":[]}", Encoding.UTF8, "application/json"),
        });
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>([.. keys]));
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/keys/rotation", request =>
            FakeServer.Json<IReadOnlyList<KeyRotationState>>([rotation(request.Uri.Query)]));
        // A member's machine can read only its own grants.
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/keys/grants", request => request.Uri.Query == "?machineId=mch_holder"
            ? FakeServer.Json<IReadOnlyList<KeyGrant>>([.. grants, .. posted.Where(g => g.MachineId == "mch_holder")])
            : new(HttpStatusCode.NotFound));
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/keys/grants/missing", _ => missing is null
            ? new(HttpStatusCode.NotFound)
            : Raw(new JsonArray([.. missing.Select(m => (JsonNode)new JsonObject { ["machineId"] = m.MachineId, ["machineKeyId"] = m.KeyId })]).ToJsonString()));
        machine.Server.On(HttpMethod.Post, "/api/w/ws_test/keys/grants", request =>
        {
            posted.Add(MessageBusJson.Deserialize<KeyGrant>(request.BodyText)!);
            return new(HttpStatusCode.Created);
        });
        return new HttpClient(machine.Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };
    }

    private static HttpResponseMessage Raw(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static PublicKeyInfo Key(KeyPair pair, string id, KeyScope scope, string? owner) => new()
    {
        KeyId = id, Scope = scope, Owner = owner, Version = 1, Algorithm = pair.PublicKey.Algorithm,
        PublicKey = pair.PublicKey.ToBase64(), Fingerprint = pair.PublicKey.Fingerprint, CreatedAt = Now,
    };
}
