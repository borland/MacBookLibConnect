// Plan Task 12 — SymmetricEncryptor fidelity tests (checklist: "SymmetricEncryptor
// encrypt/decrypt round-trip + tamper detection (bad signature throws)"). The class is a
// verbatim port of src/AuxLib.core/SymmetricEncryptor.cs (AES-256-CBC + PBKDF2-SHA256
// 100k key derivation + HMAC-SHA256 encrypt-then-MAC; layout: authSalt|keySalt|IV|cipherText|tag,
// tag = last 32 bytes). Expected behavior confirmed against the original: DecryptToString
// throws CryptographicException("Invalid signature") on any signature mismatch (constant-time
// compare) and ArgumentException("Invalid length of encrypted data") for null/short input.
// It is the crypto backbone of Configuration.json encryption (Profile.cs encrypt/decrypt) —
// the Configuration-level round-trip is covered separately in ConfigurationEncryptionTests.
using System;
using System.Security.Cryptography;
using core.audiamus.aux;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class SymmetricEncryptorTests {

  // MINIMUM_ENCRYPTED_MESSAGE_BYTE_SIZE in the ported class: authSalt(16) + keySalt(16)
  // + IV(16) + cipherText min one AES block (16, PKCS7 — Aes.Create default padding)
  // + signature tag (32) = 96.
  const int MinEncryptedMessageByteSize = 96;

  [Fact]
  public void EncryptString_DecryptToString_RoundTrips () {
    // unicode payload — the ported class signs/decrypts with UTF-8 (_stringEncoding), same as
    // the original; a non-ASCII round-trip pins that.
    const string PLAIN = "The quick brown fox — 日本語 🔒";
    const string PASSWORD = "p@ssw0rd";

    byte[] blob = SymmetricEncryptor.EncryptString (PLAIN, PASSWORD);
    Assert.True (blob.Length >= MinEncryptedMessageByteSize);
    Assert.Equal (PLAIN, SymmetricEncryptor.DecryptToString (blob, PASSWORD));

    // random salts/IV per call: the same input encrypts to a DIFFERENT blob each time
    // (original behavior — generateRandomBytes on every EncryptString)
    Assert.NotEqual (blob, SymmetricEncryptor.EncryptString (PLAIN, PASSWORD));

    // empty-string edge: PKCS7 pads to one full block, total = the 96-byte minimum
    byte[] emptyBlob = SymmetricEncryptor.EncryptString (string.Empty, PASSWORD);
    Assert.Equal (MinEncryptedMessageByteSize, emptyBlob.Length);
    Assert.Equal (string.Empty, SymmetricEncryptor.DecryptToString (emptyBlob, PASSWORD));
  }

  [Fact]
  public void DecryptToString_TamperedCipherText_ThrowsInvalidSignature () {
    byte[] blob = SymmetricEncryptor.EncryptString ("secret payload", "pw");
    // flip a byte inside the cipherText region (the HMAC tag covers everything except the
    // last 32 bytes, so any payload tamper fails the signature check BEFORE decryption)
    blob [blob.Length - 40] ^= 0xFF;

    var exc = Assert.Throws<CryptographicException> (
        () => SymmetricEncryptor.DecryptToString (blob, "pw"));
    Assert.Equal ("Invalid signature", exc.Message);
  }

  [Fact]
  public void DecryptToString_TamperedSignatureOrWrongPassword_ThrowsInvalidSignature () {
    byte[] blob = SymmetricEncryptor.EncryptString ("payload", "right-password");

    // tampered tag (last byte)
    byte[] badTag = (byte[]) blob.Clone ();
    badTag [badTag.Length - 1] ^= 0xFF;
    var exc = Assert.Throws<CryptographicException> (
        () => SymmetricEncryptor.DecryptToString (badTag, "right-password"));
    Assert.Equal ("Invalid signature", exc.Message);

    // wrong password -> different PBKDF2-derived authKey -> HMAC mismatch (the signature
    // check fires before any decryption attempt)
    exc = Assert.Throws<CryptographicException> (
        () => SymmetricEncryptor.DecryptToString (blob, "wrong-password"));
    Assert.Equal ("Invalid signature", exc.Message);

    // tampered salt region (first byte) -> different authKey derivation -> same outcome
    byte[] badSalt = (byte[]) blob.Clone ();
    badSalt [0] ^= 0xFF;
    exc = Assert.Throws<CryptographicException> (
        () => SymmetricEncryptor.DecryptToString (badSalt, "right-password"));
    Assert.Equal ("Invalid signature", exc.Message);
  }

  [Fact]
  public void DecryptToString_NullOrTooShort_ThrowsArgumentException () {
    // original contract: null or length < MINIMUM_ENCRYPTED_MESSAGE_BYTE_SIZE (96) ->
    // ArgumentException("Invalid length of encrypted data")
    var exc = Assert.Throws<ArgumentException> (
        () => SymmetricEncryptor.DecryptToString (null, "pw"));
    Assert.Equal ("Invalid length of encrypted data", exc.Message);

    exc = Assert.Throws<ArgumentException> (
        () => SymmetricEncryptor.DecryptToString (new byte [MinEncryptedMessageByteSize - 1], "pw"));
    Assert.Equal ("Invalid length of encrypted data", exc.Message);

    // exactly 96 zero bytes passes the length check but fails the signature check
    Assert.Throws<CryptographicException> (
        () => SymmetricEncryptor.DecryptToString (new byte [MinEncryptedMessageByteSize], "pw"));
  }
}