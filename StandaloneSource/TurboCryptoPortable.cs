using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TurboCore
{
    /// <summary>
    /// Windows' own cryptography (bcrypt.dll). .NET Framework computes PBKDF2 and HMAC-SHA256 in managed code, many
    /// times slower: signing in took a noticeable part of a second and every picture waited for its signature. The
    /// results are the same bytes, so older TurboRemote versions on the other PC notice nothing.
    /// </summary>
    internal static class NativeCrypto
    {
        private const uint HmacFlag = 8, ReusableFlag = 0x20;
        private const uint BlockPadding = 1;

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int BCryptOpenAlgorithmProvider(out IntPtr algorithm, string id, string implementation, uint flags);
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int BCryptSetProperty(IntPtr handle, string property, string value, int bytes, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern int BCryptDeriveKeyPBKDF2(IntPtr algorithm, byte[] password, int passwordLength, byte[] salt, int saltLength, ulong iterations, byte[] key, int keyLength, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern int BCryptCreateHash(IntPtr algorithm, out IntPtr hash, IntPtr hashObject, int hashObjectLength, byte[] secret, int secretLength, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern unsafe int BCryptHashData(IntPtr hash, byte* input, int length, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern unsafe int BCryptFinishHash(IntPtr hash, byte* output, int length, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern int BCryptDestroyHash(IntPtr hash);
        [DllImport("bcrypt.dll")]
        private static extern int BCryptGenerateSymmetricKey(IntPtr algorithm, out IntPtr key, IntPtr keyObject, int keyObjectLength, byte[] secret, int secretLength, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern unsafe int BCryptEncrypt(IntPtr key, byte* input, int inputLength, IntPtr padding, byte* iv, int ivLength, byte* output, int outputLength, out int written, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern unsafe int BCryptDecrypt(IntPtr key, byte* input, int inputLength, IntPtr padding, byte* iv, int ivLength, byte* output, int outputLength, out int written, uint flags);
        [DllImport("bcrypt.dll")]
        private static extern int BCryptDestroyKey(IntPtr key);

        // Opened once and kept for the life of the program.
        private static readonly IntPtr _hmacSha256, _aesCbc;

        /// <summary>False on a Windows without these functions; callers then use .NET's versions.</summary>
        public static readonly bool Available;

        static NativeCrypto()
        {
            try
            {
                Available =
                    BCryptOpenAlgorithmProvider(out _hmacSha256, "SHA256", null, HmacFlag) == 0 &&
                    BCryptOpenAlgorithmProvider(out _aesCbc, "AES", null, 0) == 0 &&
                    BCryptSetProperty(_aesCbc, "ChainingMode", "ChainingModeCBC", 32, 0) == 0;
            }
            catch { Available = false; }
        }

        public static byte[] Pbkdf2Sha256(string password, byte[] salt, int iterations, int length)
        {
            if (Available)
            {
                try
                {
                    byte[] secret = Encoding.UTF8.GetBytes(password);
                    byte[] key = new byte[length];
                    if (BCryptDeriveKeyPBKDF2(_hmacSha256, secret, secret.Length, salt, salt.Length, (ulong)iterations, key, length, 0) == 0) return key;
                }
                catch (EntryPointNotFoundException) { }
            }
            using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256)) return kdf.GetBytes(length);
        }

        /// <summary>
        /// AES-256-CBC and HMAC-SHA256 for one direction. Used by one thread at a time; the lock is for closing, so a
        /// session that ends while a packet is in the works never leaves Windows with a freed key.
        /// </summary>
        public sealed unsafe class Channel : IDisposable
        {
            private IntPtr _key, _mac;

            public Channel(byte[] encKey, byte[] macKey)
            {
                if (BCryptGenerateSymmetricKey(_aesCbc, out _key, IntPtr.Zero, 0, encKey, encKey.Length, 0) != 0) throw new CryptographicException("AES key");
                if (BCryptCreateHash(_hmacSha256, out _mac, IntPtr.Zero, 0, macKey, macKey.Length, ReusableFlag) != 0)
                {
                    BCryptDestroyKey(_key);
                    _key = IntPtr.Zero;
                    throw new CryptographicException("HMAC key");
                }
            }

            ~Channel() { Free(); }

            private void Free()
            {
                if (_key != IntPtr.Zero) { BCryptDestroyKey(_key); _key = IntPtr.Zero; }
                if (_mac != IntPtr.Zero) { BCryptDestroyHash(_mac); _mac = IntPtr.Zero; }
            }

            public void Dispose()
            {
                lock (this) Free();
                GC.SuppressFinalize(this);
            }

            /// <summary>Writes the encrypted <paramref name="plain"/> to <paramref name="target"/>; returns its length.</summary>
            public int Encrypt(byte* plain, int length, byte* iv16, byte* target, int room)
            {
                lock (this)
                {
                    if (_key == IntPtr.Zero) throw new ObjectDisposedException("SecurityContext");
                    byte* chain = stackalloc byte[16]; // Windows overwrites the IV it is given
                    for (int i = 0; i < 16; i++) chain[i] = iv16[i];
                    int written;
                    if (BCryptEncrypt(_key, plain, length, IntPtr.Zero, chain, 16, target, room, out written, BlockPadding) != 0) throw new CryptographicException("Encryption failed.");
                    return written;
                }
            }

            public int Decrypt(byte* cipher, int length, byte* iv16, byte* target, int room)
            {
                lock (this)
                {
                    if (_key == IntPtr.Zero) throw new ObjectDisposedException("SecurityContext");
                    byte* chain = stackalloc byte[16];
                    for (int i = 0; i < 16; i++) chain[i] = iv16[i];
                    int written;
                    if (BCryptDecrypt(_key, cipher, length, IntPtr.Zero, chain, 16, target, room, out written, BlockPadding) != 0) throw new CryptographicException("Decryption failed.");
                    return written;
                }
            }

            /// <summary>HMAC over type, sequence number, IV and ciphertext.</summary>
            public void Sign(byte type, byte* sequence8, byte* iv16, byte* cipher, int length, byte* mac32)
            {
                lock (this)
                {
                    if (_mac == IntPtr.Zero) throw new ObjectDisposedException("SecurityContext");
                    int bad = BCryptHashData(_mac, &type, 1, 0) | BCryptHashData(_mac, sequence8, 8, 0) | BCryptHashData(_mac, iv16, 16, 0) |
                              BCryptHashData(_mac, cipher, length, 0) | BCryptFinishHash(_mac, mac32, 32, 0);
                    if (bad != 0) throw new CryptographicException("HMAC failed.");
                }
            }
        }
    }

    /// <summary>
    /// One session's encryption: AES-256-CBC, then HMAC-SHA256 over the result, with a sequence number against
    /// replays. Packet: [8 sequence][16 IV][32 HMAC][ciphertext].
    /// </summary>
    public class SecurityContext : IDisposable
    {
        public const int EnvelopeHead = 8 + 16 + 32;
        private const int SignInIterations = 15000;

        public readonly byte[] EncKey;
        public readonly byte[] MacKey;
        private long _sendSeq = 0;
        private long _recvSeq = 0;

        private readonly NativeCrypto.Channel _out, _in; // null: .NET's implementation
        private readonly Aes _aes;
        private readonly RandomNumberGenerator _rng;

        public SecurityContext(string secretPinOrPassword, byte[] salt16, byte[] challenge16)
            : this(DeriveKeys(secretPinOrPassword, salt16, challenge16), true) { }

        /// <summary>From 64 bytes of key material; <paramref name="native"/> false is for tests.</summary>
        internal SecurityContext(byte[] keys64, bool native)
        {
            EncKey = new byte[32];
            MacKey = new byte[32];
            Buffer.BlockCopy(keys64, 0, EncKey, 0, 32);
            Buffer.BlockCopy(keys64, 32, MacKey, 0, 32);
            _rng = RandomNumberGenerator.Create();
            if (native && NativeCrypto.Available)
            {
                _out = new NativeCrypto.Channel(EncKey, MacKey);
                _in = new NativeCrypto.Channel(EncKey, MacKey);
                return;
            }
            _aes = Aes.Create();
            _aes.KeySize = 256;
            _aes.Key = EncKey;
            _aes.Mode = CipherMode.CBC;
            _aes.Padding = PaddingMode.PKCS7;
        }

        internal static byte[] DeriveKeys(string secret, byte[] salt16, byte[] challenge16)
        {
            byte[] salt = new byte[salt16.Length + challenge16.Length];
            Buffer.BlockCopy(salt16, 0, salt, 0, salt16.Length);
            Buffer.BlockCopy(challenge16, 0, salt, salt16.Length, challenge16.Length);
            return NativeCrypto.Pbkdf2Sha256(secret.Trim(), salt, SignInIterations, 64);
        }

        public byte[] ComputeHandshakeProof(byte[] challenge16, string roleTag)
        {
            using (HMACSHA256 hmac = new HMACSHA256(MacKey))
            {
                byte[] tagBytes = Encoding.UTF8.GetBytes(roleTag);
                byte[] buf = new byte[challenge16.Length + tagBytes.Length];
                Buffer.BlockCopy(challenge16, 0, buf, 0, challenge16.Length);
                Buffer.BlockCopy(tagBytes, 0, buf, challenge16.Length, tagBytes.Length);
                return hmac.ComputeHash(buf);
            }
        }

        public byte[] EncryptAndAuthenticate(PacketType type, byte[] plainPayload)
        {
            return EncryptPacket(type, plainPayload ?? new byte[0], 0);
        }

        /// <summary>
        /// The encrypted packet with <paramref name="room"/> free bytes in front for the caller's own header, so the
        /// payload is copied only once on its way to the network.
        /// </summary>
        public unsafe byte[] EncryptPacket(PacketType type, byte[] plain, int room)
        {
            long seq = Interlocked.Increment(ref _sendSeq);
            int cipherLength = (plain.Length / 16 + 1) * 16; // PKCS7 always adds 1 to 16 bytes
            byte[] packet = new byte[room + EnvelopeHead + cipherLength];
            byte[] iv = new byte[16];
            lock (_rng) _rng.GetBytes(iv);
            Buffer.BlockCopy(BitConverter.GetBytes(seq), 0, packet, room, 8);
            Buffer.BlockCopy(iv, 0, packet, room + 8, 16);

            if (_out != null)
            {
                fixed (byte* p = packet)
                fixed (byte* source = plain)
                {
                    byte none = 0; // "fixed" gives null for an empty array
                    byte* head = p + room;
                    _out.Encrypt(source == null ? &none : source, plain.Length, head + 8, head + EnvelopeHead, cipherLength);
                    _out.Sign((byte)type, head, head + 8, head + EnvelopeHead, cipherLength, head + 24);
                }
                return packet;
            }

            byte[] cipher;
            lock (_aes)
            {
                using (ICryptoTransform enc = _aes.CreateEncryptor(EncKey, iv)) cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
            }
            Buffer.BlockCopy(cipher, 0, packet, room + EnvelopeHead, cipher.Length);
            Buffer.BlockCopy(ManagedMac(type, packet, room, cipher.Length), 0, packet, room + 24, 32);
            return packet;
        }

        private byte[] ManagedMac(PacketType type, byte[] packet, int at, int cipherLength)
        {
            using (HMACSHA256 hmac = new HMACSHA256(MacKey))
            {
                hmac.TransformBlock(new byte[] { (byte)type }, 0, 1, null, 0);
                hmac.TransformBlock(packet, at, 24, null, 0);
                hmac.TransformFinalBlock(packet, at + EnvelopeHead, cipherLength);
                return hmac.Hash;
            }
        }

        public unsafe byte[] VerifyAndDecrypt(PacketType type, byte[] envelope)
        {
            if (envelope == null || envelope.Length < EnvelopeHead) throw new CryptographicException("Encrypted packet truncated or malformed.");

            long seq = BitConverter.ToInt64(envelope, 0);
            if (seq <= Interlocked.Read(ref _recvSeq)) throw new CryptographicException("Replay attack detected: duplicate or out-of-order sequence number.");

            int cipherLength = envelope.Length - EnvelopeHead;
            byte[] computed = new byte[32];
            if (_in != null)
            {
                fixed (byte* p = envelope)
                fixed (byte* m = computed) _in.Sign((byte)type, p, p + 8, p + EnvelopeHead, cipherLength, m);
            }
            else computed = ManagedMac(type, envelope, 0, cipherLength);

            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= computed[i] ^ envelope[24 + i];
            if (diff != 0) throw new CryptographicException("HMAC-SHA256 integrity verification failed (tampered packet).");
            if (cipherLength == 0 || cipherLength % 16 != 0) throw new CryptographicException("Encrypted packet truncated or malformed.");
            Interlocked.Exchange(ref _recvSeq, seq);

            if (_in != null)
            {
                // The last block says how much padding there is; decrypt into our own envelope and copy what counts.
                int length;
                fixed (byte* p = envelope) length = _in.Decrypt(p + EnvelopeHead, cipherLength, p + 8, p + EnvelopeHead, cipherLength);
                byte[] plain = new byte[length];
                Buffer.BlockCopy(envelope, EnvelopeHead, plain, 0, length);
                return plain;
            }
            byte[] iv = new byte[16];
            Buffer.BlockCopy(envelope, 8, iv, 0, 16);
            lock (_aes)
            {
                using (ICryptoTransform dec = _aes.CreateDecryptor(EncKey, iv)) return dec.TransformFinalBlock(envelope, EnvelopeHead, cipherLength);
            }
        }

        public void Dispose()
        {
            if (_out != null) _out.Dispose();
            if (_in != null) _in.Dispose();
            if (_aes != null) _aes.Dispose();
            if (_rng != null) _rng.Dispose();
            Array.Clear(EncKey, 0, EncKey.Length);
            Array.Clear(MacKey, 0, MacKey.Length);
        }
    }
}
