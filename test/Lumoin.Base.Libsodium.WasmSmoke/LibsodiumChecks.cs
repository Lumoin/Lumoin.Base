using System.Buffers;
using Lumoin.Base.Libsodium;

namespace Lumoin.Base.Smoke;

/// <summary>
/// The checks of the shipped Lumoin.Base.Libsodium binding, through the seams a consumer composes:
/// <see cref="BaseMemoryPool"/> as the caller-supplied scratch pool, the raw operations of
/// <see cref="LibsodiumCrypto"/>, and both key-conversion routes. In the browser they run inside
/// dotnet.wasm with libsodium.a statically linked in; on a native host against the
/// shared library beside the program.
/// </summary>
internal static class LibsodiumChecks
{
    /// <summary>Runs every libsodium check.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Run(SmokeRun run)
    {
        LibsodiumCrypto.EnsureInitialized();
        run.Check("libsodium initializes", true);
        SmokeRun.Info($"libsodium version {LibsodiumCrypto.GetVersionString()}");

        Span<byte> firstRandom = stackalloc byte[32];
        Span<byte> secondRandom = stackalloc byte[32];
        LibsodiumCrypto.RandomBytes(firstRandom);
        LibsodiumCrypto.RandomBytes(secondRandom);
        run.Check("random bytes are nonzero and differ", !firstRandom.SequenceEqual(secondRandom) && firstRandom.IndexOfAnyExcept((byte)0) >= 0);

        using var scratchPool = new BaseMemoryPool();
        using var outputPool = new BaseMemoryPool();

        SignaturesAndKeyConversion(run, scratchPool, outputPool);
        KeyAgreement(run);
        AuthenticatedEncryption(run);
        MlKem768(run, scratchPool);
        XWing(run, scratchPool);
    }


    /// <summary>Ed25519 against RFC 8032 section 7.1 test vector 1, and both conversions to X25519.</summary>
    /// <param name="run">The run the checks report to.</param>
    /// <param name="scratchPool">The pool the secret-key scratch is rented from.</param>
    /// <param name="outputPool">The pool the converted keys are rented from.</param>
    private static void SignaturesAndKeyConversion(SmokeRun run, BaseMemoryPool scratchPool, BaseMemoryPool outputPool)
    {
        Span<byte> seed = stackalloc byte[LibsodiumCrypto.Ed25519SeedLength];
        Span<byte> expectedPublicKey = stackalloc byte[LibsodiumCrypto.Ed25519PublicKeyLength];
        Span<byte> expectedSignature = stackalloc byte[LibsodiumCrypto.Ed25519SignatureLength];
        Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60", seed, out _, out _);
        Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", expectedPublicKey, out _, out _);
        Convert.FromHexString("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b", expectedSignature, out _, out _);

        using IMemoryOwner<byte> scratchOwner = LibsodiumCrypto.AllocateSecretKeyScratch(scratchPool, "The smoke's secret-key scratch allocation failed.");
        run.Check("the secret-key scratch is exactly the expanded key length", scratchOwner.Memory.Length == LibsodiumCrypto.Ed25519SecretKeyLength);

        using MemoryHandle scratchHandle = scratchOwner.Memory.Pin();
        nint scratch;
        unsafe
        {
            scratch = (nint)scratchHandle.Pointer;
        }

        Span<byte> publicKey = stackalloc byte[LibsodiumCrypto.Ed25519PublicKeyLength];
        run.Check("the seed keypair is derived", LibsodiumCrypto.SignSeedKeypair(publicKey, scratch, seed) == 0);
        run.Check("the public key matches the RFC 8032 vector", publicKey.SequenceEqual(expectedPublicKey));

        Span<byte> signature = stackalloc byte[LibsodiumCrypto.Ed25519SignatureLength];
        ReadOnlySpan<byte> message = [];
        run.Check("the empty message is signed", LibsodiumCrypto.SignDetached(signature, message, scratch) == 0);
        run.Check("the signature matches the RFC 8032 vector", signature.SequenceEqual(expectedSignature));
        run.Check("the valid signature verifies", LibsodiumCrypto.VerifyDetached(signature, message, publicKey) == 0);

        Span<byte> tampered = stackalloc byte[LibsodiumCrypto.Ed25519SignatureLength];
        signature.CopyTo(tampered);
        tampered[0] ^= 0x01;
        run.Check("a tampered signature is rejected", LibsodiumCrypto.VerifyDetached(tampered, message, publicKey) != 0);

        //Every conversion route must land on the same X25519 key pair.
        using IMemoryOwner<byte> curvePublicKeyOwner = LibsodiumKeyConversion.ConvertEd25519PublicKeyToCurve25519PublicKey(publicKey, outputPool);
        using IMemoryOwner<byte> curvePrivateKeyOwner = LibsodiumKeyConversion.ConvertEd25519PrivateKeyToCurve25519PrivateKey(seed, outputPool, scratchPool);

        Span<byte> derivedPublicKey = stackalloc byte[LibsodiumCrypto.X25519PointLength];
        run.Check("the converted scalar has a public point", LibsodiumCrypto.ScalarMultBase(derivedPublicKey, curvePrivateKeyOwner.Memory.Span) == 0);
        run.Check("the pooled conversion routes agree", derivedPublicKey.SequenceEqual(curvePublicKeyOwner.Memory.Span));

        Span<byte> rawCurvePublicKey = stackalloc byte[LibsodiumCrypto.X25519PointLength];
        Span<byte> rawCurveSecretKey = stackalloc byte[LibsodiumCrypto.X25519ScalarLength];
        run.Check("the raw conversions agree with the pooled ones",
            LibsodiumCrypto.PublicKeyToCurve25519(rawCurvePublicKey, publicKey) == 0
            && LibsodiumCrypto.SecretKeyToCurve25519(rawCurveSecretKey, scratch) == 0
            && rawCurvePublicKey.SequenceEqual(curvePublicKeyOwner.Memory.Span)
            && rawCurveSecretKey.SequenceEqual(curvePrivateKeyOwner.Memory.Span));
    }


    /// <summary>X25519: both sides of an exchange reach the same shared point.</summary>
    /// <param name="run">The run the checks report to.</param>
    private static void KeyAgreement(SmokeRun run)
    {
        Span<byte> firstScalar = stackalloc byte[LibsodiumCrypto.X25519ScalarLength];
        Span<byte> secondScalar = stackalloc byte[LibsodiumCrypto.X25519ScalarLength];
        LibsodiumCrypto.RandomBytes(firstScalar);
        LibsodiumCrypto.RandomBytes(secondScalar);

        Span<byte> firstPoint = stackalloc byte[LibsodiumCrypto.X25519PointLength];
        Span<byte> secondPoint = stackalloc byte[LibsodiumCrypto.X25519PointLength];
        Span<byte> firstShared = stackalloc byte[LibsodiumCrypto.X25519PointLength];
        Span<byte> secondShared = stackalloc byte[LibsodiumCrypto.X25519PointLength];
        run.Check("an X25519 exchange agrees on the shared point",
            LibsodiumCrypto.ScalarMultBase(firstPoint, firstScalar) == 0
            && LibsodiumCrypto.ScalarMultBase(secondPoint, secondScalar) == 0
            && LibsodiumCrypto.ScalarMult(firstShared, firstScalar, secondPoint) == 0
            && LibsodiumCrypto.ScalarMult(secondShared, secondScalar, firstPoint) == 0
            && firstShared.SequenceEqual(secondShared) && firstShared.IndexOfAnyExcept((byte)0) >= 0);
    }


    /// <summary>XChaCha20-Poly1305: a round trip, and rejection of a changed ciphertext and of changed associated data.</summary>
    /// <param name="run">The run the checks report to.</param>
    private static void AuthenticatedEncryption(SmokeRun run)
    {
        Span<byte> key = stackalloc byte[LibsodiumCrypto.XChaCha20Poly1305KeyLength];
        Span<byte> nonce = stackalloc byte[LibsodiumCrypto.XChaCha20Poly1305NonceLength];
        LibsodiumCrypto.RandomBytes(key);
        LibsodiumCrypto.RandomBytes(nonce);

        ReadOnlySpan<byte> message = "smoke"u8;
        ReadOnlySpan<byte> associatedData = "header"u8;
        Span<byte> ciphertext = stackalloc byte[message.Length + LibsodiumCrypto.XChaCha20Poly1305TagLength];
        Span<byte> decrypted = stackalloc byte[message.Length];
        run.Check("the message is encrypted", LibsodiumCrypto.AeadXChaCha20Poly1305Encrypt(ciphertext, message, associatedData, nonce, key) == 0);
        run.Check("the ciphertext decrypts to the message",
            LibsodiumCrypto.AeadXChaCha20Poly1305Decrypt(decrypted, ciphertext, associatedData, nonce, key) == 0 && decrypted.SequenceEqual(message));
        run.Check("changed associated data is rejected", LibsodiumCrypto.AeadXChaCha20Poly1305Decrypt(decrypted, ciphertext, "other"u8, nonce, key) != 0);

        ciphertext[0] ^= 0x01;
        run.Check("a tampered ciphertext is rejected", LibsodiumCrypto.AeadXChaCha20Poly1305Decrypt(decrypted, ciphertext, associatedData, nonce, key) != 0);
    }


    /// <summary>ML-KEM-768: a seeded keypair is reproducible, and an encapsulation decapsulates to the same secret.</summary>
    /// <param name="run">The run the checks report to.</param>
    /// <param name="scratchPool">The pool the secret-key scratch is rented from.</param>
    private static void MlKem768(SmokeRun run, BaseMemoryPool scratchPool)
    {
        using IMemoryOwner<byte> secretOwner = LibsodiumCrypto.AllocateSecretScratch(
            scratchPool, LibsodiumCrypto.MlKem768SecretKeyLength, "The smoke's ML-KEM-768 scratch allocation failed.");
        using MemoryHandle secretHandle = secretOwner.Memory.Pin();
        nint secret;
        unsafe
        {
            secret = (nint)secretHandle.Pointer;
        }

        Span<byte> seed = stackalloc byte[LibsodiumCrypto.MlKem768SeedLength];
        LibsodiumCrypto.RandomBytes(seed);
        Span<byte> publicKey = stackalloc byte[LibsodiumCrypto.MlKem768PublicKeyLength];
        Span<byte> repeatedPublicKey = stackalloc byte[LibsodiumCrypto.MlKem768PublicKeyLength];
        run.Check("an ML-KEM-768 seed gives the same keypair each time",
            LibsodiumCrypto.MlKem768SeedKeypair(publicKey, secret, seed) == 0
            && LibsodiumCrypto.MlKem768SeedKeypair(repeatedPublicKey, secret, seed) == 0
            && publicKey.SequenceEqual(repeatedPublicKey));

        run.Check("an ML-KEM-768 keypair is generated", LibsodiumCrypto.MlKem768Keypair(publicKey, secret) == 0 && !publicKey.SequenceEqual(repeatedPublicKey));

        Span<byte> ciphertext = stackalloc byte[LibsodiumCrypto.MlKem768CiphertextLength];
        Span<byte> encapsulated = stackalloc byte[LibsodiumCrypto.MlKem768SharedSecretLength];
        Span<byte> decapsulated = stackalloc byte[LibsodiumCrypto.MlKem768SharedSecretLength];
        run.Check("an ML-KEM-768 encapsulation decapsulates to the same secret",
            LibsodiumCrypto.MlKem768Encapsulate(ciphertext, encapsulated, publicKey) == 0
            && LibsodiumCrypto.MlKem768Decapsulate(decapsulated, ciphertext, secret) == 0
            && decapsulated.SequenceEqual(encapsulated) && encapsulated.IndexOfAnyExcept((byte)0) >= 0);
    }


    /// <summary>The X-Wing hybrid KEM, which runs ML-KEM-768 and X25519 inside the library.</summary>
    /// <param name="run">The run the checks report to.</param>
    /// <param name="scratchPool">The pool the secret-key scratch is rented from.</param>
    private static void XWing(SmokeRun run, BaseMemoryPool scratchPool)
    {
        using IMemoryOwner<byte> secretOwner = LibsodiumCrypto.AllocateSecretScratch(
            scratchPool, LibsodiumCrypto.XWingSecretKeyLength, "The smoke's X-Wing scratch allocation failed.");
        using MemoryHandle secretHandle = secretOwner.Memory.Pin();
        nint secret;
        unsafe
        {
            secret = (nint)secretHandle.Pointer;
        }

        Span<byte> seed = stackalloc byte[LibsodiumCrypto.XWingSeedLength];
        LibsodiumCrypto.RandomBytes(seed);
        Span<byte> publicKey = stackalloc byte[LibsodiumCrypto.XWingPublicKeyLength];
        Span<byte> repeatedPublicKey = stackalloc byte[LibsodiumCrypto.XWingPublicKeyLength];
        run.Check("an X-Wing seed gives the same keypair each time",
            LibsodiumCrypto.XWingSeedKeypair(publicKey, secret, seed) == 0
            && LibsodiumCrypto.XWingSeedKeypair(repeatedPublicKey, secret, seed) == 0
            && publicKey.SequenceEqual(repeatedPublicKey));

        run.Check("an X-Wing keypair is generated", LibsodiumCrypto.XWingKeypair(publicKey, secret) == 0 && !publicKey.SequenceEqual(repeatedPublicKey));

        Span<byte> ciphertext = stackalloc byte[LibsodiumCrypto.XWingCiphertextLength];
        Span<byte> encapsulated = stackalloc byte[LibsodiumCrypto.XWingSharedSecretLength];
        Span<byte> decapsulated = stackalloc byte[LibsodiumCrypto.XWingSharedSecretLength];
        run.Check("an X-Wing encapsulation decapsulates to the same secret",
            LibsodiumCrypto.XWingEncapsulate(ciphertext, encapsulated, publicKey) == 0
            && LibsodiumCrypto.XWingDecapsulate(decapsulated, ciphertext, secret) == 0
            && decapsulated.SequenceEqual(encapsulated) && encapsulated.IndexOfAnyExcept((byte)0) >= 0);
    }
}
