using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Security;

namespace MessageBus.Crypto;

/// <summary>
/// Central account seals: an agent account's credential sealed to one machine's device key and signed by the device key
/// of the machine that sealed it. The service stores them and can't open them; the receiving machine checks the
/// signature and opens its own.
/// </summary>
public static class AccountSealCrypto
{
    /// <summary>Seals <paramref name="credential"/> to the machine that owns <paramref name="machineKey"/>.</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="accountId">The account (empty while it is being created; the service fills it in and signs nothing it changes).</param>
    /// <param name="version">The credential version.</param>
    /// <param name="credential">The credential, UTF-8.</param>
    /// <param name="machineKey">The receiving machine's device key.</param>
    /// <param name="signerKey">The sealing machine's device key record.</param>
    /// <param name="signer">The sealing machine's device private key.</param>
    public static CentralAccountSeal Seal(string workspaceId, string accountId, int version, ReadOnlySpan<byte> credential,
        PublicKeyInfo machineKey, PublicKeyInfo signerKey, KeyPair signer)
    {
        if (machineKey.Scope != KeyScope.Machine || machineKey.Owner is null)
            throw new ArgumentException("Account seals are sealed to a machine key.", nameof(machineKey));
        if (signerKey.Scope != KeyScope.Machine || signerKey.Owner is null || signer.PublicKey.Fingerprint != signerKey.Fingerprint)
            throw new ArgumentException("The signer must be this machine's own device key.", nameof(signer));
        var sealedText = SealText(credential, machineKey);
        var unsigned = new CentralAccountSeal
        {
            AccountId = accountId, Version = version, MachineId = machineKey.Owner, Sealed = sealedText,
            SealedBy = signerKey.Owner, SigningKeyId = signerKey.KeyId, Signature = "",
        };
        return unsigned with { Signature = signer.Sign(CanonicalString(workspaceId, unsigned)) };
    }

    /// <summary>True when <paramref name="seal"/> was signed by <paramref name="signerKey"/>, the sealing machine's device key.</summary>
    /// <param name="seal">The seal.</param>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="signerKey">The machine key named by <see cref="CentralAccountSeal.SigningKeyId"/>, from a source the verifier trusts.</param>
    public static bool Verify(CentralAccountSeal seal, string workspaceId, PublicKeyInfo signerKey)
    {
        if (signerKey.Scope != KeyScope.Machine || signerKey.KeyId != seal.SigningKeyId || signerKey.Owner != seal.SealedBy) return false;
        PublicKey signer;
        try { signer = PublicKey.FromInfo(signerKey); }
        catch (CryptographicException) { return false; }
        return signer.Verify(CanonicalString(workspaceId, seal), seal.Signature)
               || (seal.Version == 1 && signer.Verify(CanonicalString(workspaceId, seal with { AccountId = "" }), seal.Signature));
    }

    /// <summary>Checks <paramref name="seal"/> (<see cref="Verify"/>) and opens it with this machine's device key.</summary>
    /// <param name="seal">The seal.</param>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="signerKey">The sealing machine's device key.</param>
    /// <param name="machineKeys">This machine's keys (its device key at least).</param>
    /// <returns>The credential, UTF-8. Clear it after use.</returns>
    /// <exception cref="CryptographicException">The signature or the sealed credential doesn't check out.</exception>
    public static byte[] Open(CentralAccountSeal seal, string workspaceId, PublicKeyInfo signerKey, IKeyRing machineKeys)
    {
        if (!Verify(seal, workspaceId, signerKey))
            throw new CryptographicException($"The seal of account {seal.AccountId} has a bad signature.");
        return OpenText(seal.Sealed, machineKeys);
    }

    /// <summary>
    /// Seals <paramref name="value"/> to <paramref name="machineKey"/> in the form of <see cref="CentralAccountSeal.Sealed"/>
    /// (<c>&lt;encryption JSON, base64url&gt;.&lt;ciphertext, base64url&gt;</c>), with no signature: an agent key
    /// (<see cref="AgentKeyGrant.Sealed"/>) as the service hands it to one machine.
    /// </summary>
    /// <param name="value">The value, UTF-8.</param>
    /// <param name="machineKey">The receiving machine's device key.</param>
    public static string SealText(ReadOnlySpan<byte> value, PublicKeyInfo machineKey)
    {
        var sealedBytes = MessageCrypto.Seal(value, machineKey);
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(MessageBusJson.Serialize(sealedBytes.Encryption)))
               + "." + Base64Url.EncodeToString(sealedBytes.Ciphertext);
    }

    /// <summary>
    /// Opens a value sealed with <see cref="SealText"/> (or a seal's <see cref="CentralAccountSeal.Sealed"/>) with this
    /// machine's device key. It checks no signature: use <see cref="Open"/> for a central account's seal.
    /// </summary>
    /// <param name="sealedText">The sealed value.</param>
    /// <param name="machineKeys">This machine's keys (its device key at least).</param>
    /// <returns>The value, UTF-8. Clear it after use.</returns>
    /// <exception cref="CryptographicException">The sealed value isn't in the expected form or doesn't open here.</exception>
    public static byte[] OpenText(string sealedText, IKeyRing machineKeys)
    {
        var dot = sealedText.IndexOf('.');
        if (dot <= 0 || dot == sealedText.Length - 1)
            throw new CryptographicException("The sealed credential isn't in the expected form.");
        EncryptionInfo encryption;
        byte[] ciphertext;
        try
        {
            encryption = MessageBusJson.Deserialize<EncryptionInfo>(Encoding.UTF8.GetString(Base64Url.DecodeFromChars(sealedText.AsSpan(0, dot))))
                         ?? throw new CryptographicException("The sealed credential has no encryption details.");
            ciphertext = Base64Url.DecodeFromChars(sealedText.AsSpan(dot + 1));
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        {
            throw new CryptographicException("The sealed credential isn't in the expected form.", e);
        }
        return MessageCrypto.Open(ciphertext, encryption, machineKeys);
    }

    /// <summary>
    /// The exact text a seal's signature covers, one field per line: a version tag, the workspace id, the account id
    /// (empty for a version 1 seal sent with the account's creation), the version, the receiving machine, the SHA-256
    /// of <see cref="CentralAccountSeal.Sealed"/>, the sealing machine and its key id.
    /// </summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="seal">The seal.</param>
    public static string CanonicalString(string workspaceId, CentralAccountSeal seal) =>
        string.Join('\n',
            "mbus-account-seal-v1",
            workspaceId,
            seal.AccountId,
            seal.Version.ToString(CultureInfo.InvariantCulture),
            seal.MachineId,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seal.Sealed))),
            seal.SealedBy,
            seal.SigningKeyId);
}
