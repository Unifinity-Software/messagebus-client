using System.Security.Cryptography;
using System.Text;
using MessageBus.Contracts.Security;
using Xunit;

namespace MessageBus.Crypto.Tests;

/// <summary>
/// A central account's sign-in reaches a machine only through a seal to its device key signed by the sealing machine:
/// the assigned machine opens it, another machine can't, and a seal the service changed or redirected is refused.
/// </summary>
public sealed class AccountSealTests : IDisposable
{
    private const string Workspace = "w101";
    private readonly KeyPair _laptop = KeyPair.GenerateP256();
    private readonly KeyPair _runner = KeyPair.GenerateP256();
    private readonly KeyPair _other = KeyPair.GenerateP256();
    private readonly PublicKeyInfo _laptopInfo;
    private readonly PublicKeyInfo _runnerInfo;
    private readonly PublicKeyInfo _otherInfo;

    public AccountSealTests()
    {
        _laptopInfo = TestKeys.Info(_laptop, KeyScope.Machine, "mch_laptop");
        _runnerInfo = TestKeys.Info(_runner, KeyScope.Machine, "mch_runner");
        _otherInfo = TestKeys.Info(_other, KeyScope.Machine, "mch_other");
    }

    public void Dispose()
    {
        _laptop.Dispose();
        _runner.Dispose();
        _other.Dispose();
    }

    [Fact]
    public void The_assigned_machine_opens_its_seal_and_a_changed_or_redirected_seal_is_refused()
    {
        var token = Encoding.UTF8.GetBytes("sk-ant-oat01-example-token-for-tests-only");
        // Sent with the account's creation, before it has an id; the service then names the account.
        var created = AccountSealCrypto.Seal(Workspace, "", 1, token, _runnerInfo, _laptopInfo, _laptop) with { AccountId = "acc_1" };

        using var runner = TestKeys.Ring(_runnerInfo, _runner);
        Assert.Equal(token, AccountSealCrypto.Open(created, Workspace, _laptopInfo, runner));

        using var other = TestKeys.Ring(_otherInfo, _other);
        Assert.ThrowsAny<CryptographicException>(() => AccountSealCrypto.Open(created, Workspace, _laptopInfo, other));

        var later = AccountSealCrypto.Seal(Workspace, "acc_1", 2, token, _runnerInfo, _laptopInfo, _laptop);
        Assert.True(AccountSealCrypto.Verify(later, Workspace, _laptopInfo));
        Assert.False(AccountSealCrypto.Verify(later with { AccountId = "acc_2" }, Workspace, _laptopInfo));
        Assert.False(AccountSealCrypto.Verify(later with { MachineId = "mch_other" }, Workspace, _laptopInfo));
        Assert.False(AccountSealCrypto.Verify(later with { Version = 3 }, Workspace, _laptopInfo));
        // Only a version 1 seal may have been signed before the account had an id.
        Assert.False(AccountSealCrypto.Verify(AccountSealCrypto.Seal(Workspace, "", 2, token, _runnerInfo, _laptopInfo, _laptop) with { AccountId = "acc_1" },
            Workspace, _laptopInfo));
        // Signed by a machine other than the one it names.
        Assert.False(AccountSealCrypto.Verify(later, Workspace, _otherInfo));
    }
}
