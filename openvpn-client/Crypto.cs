using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace VetroOvpn
{
    static class Hashes
    {
        public static string Canonical(string n)
        {
            switch ((n ?? "").ToUpperInvariant().Replace("-", "").Replace("RSA", ""))
            {
                case "SHA1": case "SHA": return "SHA1";
                case "SHA256": case "SHA2256": return "SHA256";
                case "SHA384": case "SHA2384": return "SHA384";
                case "SHA512": case "SHA2512": return "SHA512";
                default: return null;
            }
        }

        public static HashAlgorithmName Name(string canonical) { return new HashAlgorithmName(canonical); }
        public static int Size(string canonical) { return canonical == "SHA1" ? 20 : int.Parse(canonical.Substring(3)) / 8; }
    }

    static class Suites
    {
        public static bool Known(string c)
        {
            switch (c) { case "AES-128-GCM": case "AES-192-GCM": case "AES-256-GCM": case "AES-128-CBC": case "AES-192-CBC": case "AES-256-CBC": return true; default: return false; }
        }
        public static int KeyBytes(string c) { return int.Parse(c.Substring(4, 3)) / 8; }
        public static bool Aead(string c) { return c.EndsWith("GCM", StringComparison.Ordinal); }
    }

    static class Prf
    {
        static void Expand(HashAlgorithmName h, byte[] secret, byte[] seed, byte[] into)
        {
            using (var mac = IncrementalHash.CreateHMAC(h, secret))
            {
                mac.AppendData(seed);
                byte[] a = mac.GetHashAndReset();
                for (int at = 0; at < into.Length;)
                {
                    mac.AppendData(a); mac.AppendData(seed);
                    byte[] block = mac.GetHashAndReset();
                    for (int i = 0; i < block.Length && at < into.Length; i++) into[at++] ^= block[i];
                    mac.AppendData(a);
                    a = mac.GetHashAndReset();
                }
            }
        }

        /// <summary>The TLS 1.0 PRF, which OpenVPN uses to derive its keys (key method 2).</summary>
        public static byte[] Tls1(byte[] secret, string label, int length, params byte[][] seeds)
        {
            byte[] seed = Bytes.Join(Encoding.ASCII.GetBytes(label), Bytes.Join(seeds));
            int half = (secret.Length + 1) / 2;
            var output = new byte[length];
            Expand(HashAlgorithmName.MD5, Bytes.Slice(secret, 0, half), seed, output);
            Expand(HashAlgorithmName.SHA1, Bytes.Slice(secret, secret.Length - half, half), seed, output);
            return output;
        }
    }

    static class Bytes
    {
        public static byte[] Slice(byte[] b, int at, int n) { var r = new byte[n]; Buffer.BlockCopy(b, at, r, 0, n); return r; }
        public static byte[] Join(params byte[][] parts)
        {
            int n = 0; foreach (var p in parts) n += p.Length;
            var r = new byte[n]; n = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, n, p.Length); n += p.Length; }
            return r;
        }
        public static byte[] Random(int n) { var b = new byte[n]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(b); return b; }
        public static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
        public static uint U32(byte[] b, int at) { return BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(b, at, 4)); }
        public static bool Same(byte[] a, byte[] b) { return CryptographicOperations.FixedTimeEquals(a, b); }
    }

    // ---- The outer layer of control packets: nothing, tls-auth (an HMAC) or tls-crypt (HMAC and encryption) -------------

    abstract class Guard
    {
        public abstract int Overhead { get; }
        public abstract byte[] Wrap(byte head, byte[] sid, byte[] rest);
        public abstract byte[] Unwrap(byte[] p, int n);          // what follows the session id, or null when it is not genuine

        public static Guard For(Config c)
        {
            if (c.TlsCrypt != null) return new CryptGuard(c.TlsCrypt);
            if (c.TlsAuth != null) return new AuthGuard(c.TlsAuth, c.KeyDirection, c.Auth);
            return new PlainGuard();
        }
    }

    class PlainGuard : Guard
    {
        public override int Overhead { get { return 0; } }
        public override byte[] Wrap(byte head, byte[] sid, byte[] rest) { return Bytes.Join(new[] { head }, sid, rest); }
        public override byte[] Unwrap(byte[] p, int n) { return n < 9 ? null : Bytes.Slice(p, 9, n - 9); }
    }

    class AuthGuard : Guard
    {
        readonly byte[] sendKey, recvKey; readonly HashAlgorithmName hash; readonly int size;
        readonly byte[] time = Bytes.U32((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        uint id;

        public AuthGuard(byte[] key, int direction, string auth)
        {
            size = Hashes.Size(auth); hash = Hashes.Name(auth);
            sendKey = Bytes.Slice(key, direction == 1 ? 192 : 64, size);
            recvKey = Bytes.Slice(key, direction == 0 ? 192 : 64, size);
        }

        byte[] Mac(byte[] key, params byte[][] parts)
        {
            using (var h = IncrementalHash.CreateHMAC(hash, key)) { foreach (var p in parts) h.AppendData(p); return h.GetHashAndReset(); }
        }

        public override int Overhead { get { return size + 8; } }

        public override byte[] Wrap(byte head, byte[] sid, byte[] rest)
        {
            byte[] h = { head }, stamp = Bytes.Join(Bytes.U32(++id), time);
            return Bytes.Join(h, sid, Mac(sendKey, stamp, h, sid, rest), stamp, rest);
        }

        public override byte[] Unwrap(byte[] p, int n)
        {
            if (n < 9 + size + 8) return null;
            byte[] rest = Bytes.Slice(p, 9 + size + 8, n - 9 - size - 8);
            byte[] want = Mac(recvKey, Bytes.Slice(p, 9 + size, 8), Bytes.Slice(p, 0, 9), rest);
            return Bytes.Same(want, Bytes.Slice(p, 9, size)) ? rest : null;
        }
    }

    class CryptGuard : Guard
    {
        readonly byte[] sendEnc, sendMac, recvEnc, recvMac;
        readonly byte[] time = Bytes.U32((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        uint id;

        public CryptGuard(byte[] key)
        {
            recvEnc = Bytes.Slice(key, 0, 32); recvMac = Bytes.Slice(key, 64, 32);
            sendEnc = Bytes.Slice(key, 128, 32); sendMac = Bytes.Slice(key, 192, 32);
        }

        public override int Overhead { get { return 8 + 32; } }

        static byte[] Ctr(byte[] key, byte[] iv, byte[] data)
        {
            var blocks = new byte[(data.Length + 15) / 16 * 16];
            var counter = (byte[])iv.Clone();
            for (int i = 0; i < blocks.Length; i += 16)
            {
                Buffer.BlockCopy(counter, 0, blocks, i, 16);
                for (int k = 15; k >= 0 && ++counter[k] == 0; k--) { }
            }
            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None; aes.Key = key;
                using (var e = aes.CreateEncryptor()) if (blocks.Length > 0) e.TransformBlock(blocks, 0, blocks.Length, blocks, 0);
            }
            var r = new byte[data.Length];
            for (int i = 0; i < r.Length; i++) r[i] = (byte)(data[i] ^ blocks[i]);
            return r;
        }

        static byte[] Mac(byte[] key, byte[] ad, byte[] plain)
        {
            using (var h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key)) { h.AppendData(ad); h.AppendData(plain); return h.GetHashAndReset(); }
        }

        public override byte[] Wrap(byte head, byte[] sid, byte[] rest)
        {
            byte[] ad = Bytes.Join(new[] { head }, sid, Bytes.U32(++id), time);
            byte[] tag = Mac(sendMac, ad, rest);
            return Bytes.Join(ad, tag, Ctr(sendEnc, Bytes.Slice(tag, 0, 16), rest));
        }

        public override byte[] Unwrap(byte[] p, int n)
        {
            if (n < 17 + 32) return null;
            byte[] tag = Bytes.Slice(p, 17, 32);
            byte[] plain = Ctr(recvEnc, Bytes.Slice(tag, 0, 16), Bytes.Slice(p, 49, n - 49));
            return Bytes.Same(Mac(recvMac, Bytes.Slice(p, 0, 17), plain), tag) ? plain : null;
        }
    }

    // ---- Data packets ---------------------------------------------------------------------------------------------------

    /// <summary>Refuses packets seen before, and those too old to tell.</summary>
    class Replay
    {
        const int Size = 2048;
        readonly ulong[] bits = new ulong[Size / 64];
        uint top;

        public bool Accept(uint id)
        {
            if (id == 0) return false;
            if (id > top)
            {
                uint jump = id - top;
                if (jump >= Size) Array.Clear(bits, 0, bits.Length);
                else for (uint i = top + 1; i != id + 1; i++) bits[i % Size / 64] &= ~(1UL << (int)(i % 64));
                top = id;
            }
            else if (top - id >= Size) return false;
            ulong mask = 1UL << (int)(id % 64);
            ref ulong w = ref bits[id % Size / 64];
            if ((w & mask) != 0) return false;
            w |= mask;
            return true;
        }
    }

    /// <summary>
    /// One set of data keys. Seal and Open work on whole packets and are each called by one thread at a time (Seal under a
    /// lock, since keepalives share it with traffic).
    /// </summary>
    abstract class DataKey : IDisposable
    {
        public const int Head = 128;                    // room Seal needs before the plaintext
        readonly Replay replay = new Replay();
        protected uint sent;
        public uint Sent { get { return sent; } }

        public static DataKey Create(string cipher, string auth, byte[] keys)
        {
            int k = Suites.KeyBytes(cipher);
            if (Suites.Aead(cipher)) return new GcmKey(Bytes.Slice(keys, 0, k), Bytes.Slice(keys, 64, 8), Bytes.Slice(keys, 128, k), Bytes.Slice(keys, 192, 8));
            int h = Hashes.Size(auth);
            return new CbcKey(Bytes.Slice(keys, 0, k), Bytes.Slice(keys, 64, h), Bytes.Slice(keys, 128, k), Bytes.Slice(keys, 192, h), auth);
        }

        /// <summary>Encrypts buf[at..at+n) into output, after the header (1 byte, or 4 with a peer id). Returns the packet's length.</summary>
        public abstract int Seal(byte[] buf, int at, int n, byte[] header, byte[] output);

        /// <summary>Checks and decrypts a packet whose header is hn bytes, into output. Returns the length, or -1.</summary>
        public int Open(byte[] p, int n, int hn, byte[] output)
        {
            int r = Decrypt(p, n, hn, output, out uint id);
            return r >= 0 && replay.Accept(id) ? r : -1;
        }

        protected abstract int Decrypt(byte[] p, int n, int hn, byte[] output, out uint id);
        public abstract void Dispose();
    }

    class GcmKey : DataKey
    {
        readonly AesGcm enc, dec;
        readonly byte[] sendNonce = new byte[12], recvNonce = new byte[12];

        public GcmKey(byte[] ek, byte[] eiv, byte[] dk, byte[] div)
        {
#pragma warning disable SYSLIB0053
            enc = new AesGcm(ek); dec = new AesGcm(dk);
#pragma warning restore SYSLIB0053
            Buffer.BlockCopy(eiv, 0, sendNonce, 4, 8); Buffer.BlockCopy(div, 0, recvNonce, 4, 8);
        }

        public override int Seal(byte[] buf, int at, int n, byte[] header, byte[] o)
        {
            int hn = header.Length;
            Buffer.BlockCopy(header, 0, o, 0, hn);
            BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(o, hn, 4), ++sent);
            Buffer.BlockCopy(o, hn, sendNonce, 0, 4);
            var ad = hn == 4 ? new ReadOnlySpan<byte>(o, 0, 8) : new ReadOnlySpan<byte>(o, hn, 4);   // DATA_V1 does not authenticate its opcode
            enc.Encrypt(sendNonce, new ReadOnlySpan<byte>(buf, at, n), new Span<byte>(o, hn + 20, n), new Span<byte>(o, hn + 4, 16), ad);
            return hn + 20 + n;
        }

        protected override int Decrypt(byte[] p, int n, int hn, byte[] o, out uint id)
        {
            id = 0;
            int len = n - hn - 20;
            if (len <= 0 || len > o.Length) return -1;
            id = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(p, hn, 4));
            Buffer.BlockCopy(p, hn, recvNonce, 0, 4);
            var ad = hn == 4 ? new ReadOnlySpan<byte>(p, 0, 8) : new ReadOnlySpan<byte>(p, hn, 4);
            try { dec.Decrypt(recvNonce, new ReadOnlySpan<byte>(p, hn + 20, len), new ReadOnlySpan<byte>(p, hn + 4, 16), new Span<byte>(o, 0, len), ad); }
            catch (CryptographicException) { return -1; }
            return len;
        }

        public override void Dispose() { enc.Dispose(); dec.Dispose(); }
    }

    /// <summary>
    /// AES-CBC with an HMAC. One long-lived encryptor and decryptor instead of a new pair per packet, which would dominate
    /// the cost on a TV:
    ///  - Encrypting: the encryptor runs one endless CBC chain. Each packet first feeds it a random block, whose ciphertext
    ///    is the packet's IV: E(random xor previous) cannot be predicted, and the blocks after it are ordinary CBC under it.
    ///  - Decrypting: all blocks at once through AES-ECB, then each is xored with the ciphertext before it, which is CBC.
    /// </summary>
    class CbcKey : DataKey
    {
        readonly Aes encAes, decAes; readonly ICryptoTransform enc, dec;
        readonly IncrementalHash sendMac, recvMac; readonly int hs; readonly byte[] mac = new byte[64];
        readonly RandomNumberGenerator rng = RandomNumberGenerator.Create();

        public CbcKey(byte[] ek, byte[] eh, byte[] dk, byte[] dh, string auth)
        {
            hs = Hashes.Size(auth);
            encAes = Aes.Create(); encAes.Mode = CipherMode.CBC; encAes.Padding = PaddingMode.None; encAes.Key = ek; encAes.IV = Bytes.Random(16); enc = encAes.CreateEncryptor();
            decAes = Aes.Create(); decAes.Mode = CipherMode.ECB; decAes.Padding = PaddingMode.None; decAes.Key = dk; dec = decAes.CreateDecryptor();
            sendMac = IncrementalHash.CreateHMAC(Hashes.Name(auth), eh); recvMac = IncrementalHash.CreateHMAC(Hashes.Name(auth), dh);
        }

        public override int Seal(byte[] buf, int at, int n, byte[] header, byte[] o)
        {
            int hn = header.Length, iv = hn + hs;
            BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(buf, at - 4, 4), ++sent);
            at -= 4; n += 4;
            int pad = 16 - n % 16;
            for (int i = 0; i < pad; i++) buf[at + n + i] = (byte)pad;
            n += pad;
            rng.GetBytes(buf, at - 16, 16);
            enc.TransformBlock(buf, at - 16, n + 16, o, iv);
            Buffer.BlockCopy(header, 0, o, 0, hn);
            sendMac.AppendData(o, iv, n + 16);
            sendMac.TryGetHashAndReset(new Span<byte>(o, hn, hs), out _);
            return iv + 16 + n;
        }

        protected override int Decrypt(byte[] p, int n, int hn, byte[] o, out uint id)
        {
            id = 0;
            int iv = hn + hs, ct = iv + 16, len = n - ct;
            if (len <= 0 || len % 16 != 0 || len > o.Length) return -1;
            recvMac.AppendData(p, iv, len + 16);
            recvMac.TryGetHashAndReset(mac, out _);
            if (!CryptographicOperations.FixedTimeEquals(new ReadOnlySpan<byte>(mac, 0, hs), new ReadOnlySpan<byte>(p, hn, hs))) return -1;
            dec.TransformBlock(p, ct, len, o, 0);
            var x = MemoryMarshal.Cast<byte, ulong>(new Span<byte>(o, 0, len));
            var prev = new ReadOnlySpan<byte>(p, iv, len);
            for (int i = 0; i < x.Length; i++) x[i] ^= MemoryMarshal.Read<ulong>(prev.Slice(i * 8));
            int pad = o[len - 1];
            if (pad == 0 || pad > 16 || len - pad < 4) return -1;
            id = BinaryPrimitives.ReadUInt32BigEndian(o);
            Buffer.BlockCopy(o, 4, o, 0, len - pad - 4);
            return len - pad - 4;
        }

        public override void Dispose() { enc.Dispose(); dec.Dispose(); encAes.Dispose(); decAes.Dispose(); sendMac.Dispose(); recvMac.Dispose(); rng.Dispose(); }
    }
}
