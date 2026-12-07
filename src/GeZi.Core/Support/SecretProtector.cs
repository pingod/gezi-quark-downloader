// GeZi —— 夸克网盘下载器 (Quark netdisk downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 加密/解密本地敏感字符串（Cookie 登录态等）。
    ///
    /// 平台分成两条实现，**对外接口与密文前缀完全一致**，上层无需关心：
    ///
    /// - <b>Windows（net48）</b>：Windows DPAPI（<c>ProtectedData</c>），作用域 CurrentUser。
    ///   密文只能被同一台机器的同一个 Windows 用户解开 —— 这正是我们要的。
    ///
    /// - <b>Linux / macOS（net8.0）</b>：DPAPI 不存在，改用 **AES-256-GCM + 本机密钥文件**。
    ///   密钥放在 <c>~/.config/GeZi/secret.key</c>（权限 0600），首次使用时随机生成。
    ///   安全性定位与 DPAPI 相当：能读到你用户目录的人本来也就能读到配置文件，
    ///   这里防的是「配置文件被误同步/误拷贝到别处」，不是防本机同用户攻击。
    ///   密钥文件丢失 → 旧密文解不开，程序按「未登录」处理并让你重新登录，不会崩。
    ///
    /// 通用约定：
    /// - 密文以 "enc:v1:" 前缀标记，用于识别与平滑迁移：
    ///   读到没有前缀的字符串 → 视为旧版明文，直接返回原文，下次保存时自动加密。
    /// - 加密失败必须 fail-closed：宁可这次不保存，也不能把明文 Cookie 写进配置。
    ///   解密失败返回空串，让调用方按「未登录」处理，绝不因加密问题让程序起不来。
    /// </summary>
    public static class SecretProtector
    {
        /// <summary>加密不可用/加密失败。调用方应拒绝保存并提示用户，而不是落明文。</summary>
        public sealed class SecretProtectionException : Exception
        {
            public SecretProtectionException(string message, Exception inner)
                : base(message, inner) { }
        }

        private const string Prefix = "enc:v1:";

        // 额外的熵，防止别的程序用无参 DPAPI 直接解出我们的数据
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("GeZi.Downloader.Cookie.v1");

        /// <summary>
        /// 诊断出口：Core 层没有日志设施，这里只留一个回调，由 <c>App</c> 启动时接到 GeZi.log。
        /// <para>用它报的是「用户必须知道」的事（例如密钥文件读不出来），不是过程细节。</para>
        /// </summary>
        public static Action<string> DiagSink { get; set; }

        /// <summary>是否已加密（带我们的前缀标记）。</summary>
        public static bool IsProtected(string value)
            => !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>
        /// 字段级加密：空值原样返回；已是密文原样返回。
        /// <para>
        /// 与 <see cref="Protect"/> 的区别只在**空值语义**：<c>Protect("")</c> 返回空串，
        /// 而本方法把 <c>null</c> 也原样返回（<c>null</c> 而非空串），
        /// 这样「字段本来没有」与「字段是空字符串」在历史记录里仍然可区分。
        /// WPF 版的 <c>HistoryStore</c> 依赖这一点。
        /// </para>
        /// </summary>
        public static string ProtectField(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return plain;
            if (IsProtected(plain)) return plain;

            string hit;
            if (TryMemo(MemoPlainToCipher, plain, out hit))
                return hit;

            string cipher = Protect(plain);
            PutMemo(MemoPlainToCipher, plain, cipher);
            return cipher;
        }

        /// <summary>字段级解密：无前缀视为旧明文原样返回；解不开返回空串（绝不返回乱码）。</summary>
        public static string UnprotectField(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return stored;

            string hit;
            if (TryMemo(MemoCipherToPlain, stored, out hit))
                return hit;

            string plain = Unprotect(stored);
            // 解不开（空串）不入缓存：那通常是换机器/换用户，不该被缓存固定下来。
            if (!string.IsNullOrEmpty(plain))
                PutMemo(MemoCipherToPlain, stored, plain);
            return plain;
        }

        /// <summary>
        /// 字段级加解密的记忆化缓存（2026-12-04）。
        /// <para>
        /// 🚨 为什么需要：<c>GeZi.state.json</c> 是「Load 整份 → 改一块 → Save 整份」的模型，
        /// 每次保存都要对 N 个未完成任务的 4 个敏感字段各做一次 DPAPI 往返
        /// （2000 个任务 = 8000 次加密 + 8000 次解密）。单次 CryptProtectData 是几十微秒，
        /// 一次保存就是几百毫秒，而且全压在 UI 线程上 ——
        /// 「取完一批直链就卡死」里，签名去重只能减少调用**次数**，减不掉单次成本。
        /// </para>
        /// <para>
        /// 同一明文的密文可以复用（DPAPI blob 只要求「当前用户能解开」），
        /// 同一密文的明文更是确定的，所以两个方向都能缓存。上限 4096 条，满了整体清空 ——
        /// 缓存只负责加速，清空的代价只是下一次保存慢回去。内存里本来就有明文
        /// （任务对象的字段），这里不引入新的暴露面。
        /// </para>
        /// </summary>
        private const int MaxMemoEntries = 4096;

        private static readonly object MemoLock = new object();
        private static readonly Dictionary<string, string> MemoPlainToCipher =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> MemoCipherToPlain =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private static bool TryMemo(Dictionary<string, string> memo, string key, out string value)
        {
            lock (MemoLock)
            {
                return memo.TryGetValue(key, out value);
            }
        }

        private static void PutMemo(Dictionary<string, string> memo, string key, string value)
        {
            lock (MemoLock)
            {
                if (memo.Count >= MaxMemoEntries)
                    memo.Clear();
                memo[key] = value;
            }
        }

        /// <summary>清空记忆化缓存（自检用）。</summary>
        public static void ClearFieldCache()
        {
            lock (MemoLock)
            {
                MemoPlainToCipher.Clear();
                MemoCipherToPlain.Clear();
            }
        }

        /// <summary>
        /// 加密明文。已是密文则原样返回；空字符串返回空字符串。
        /// </summary>
        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain))
                return "";
            if (IsProtected(plain))
                return plain;

            try
            {
                byte[] raw = Encoding.UTF8.GetBytes(plain);
                return Prefix + Convert.ToBase64String(ProtectRaw(raw));
            }
            catch (Exception ex)
            {
                // 加密不可用（极罕见：用户配置文件损坏等）→ 拒绝保存。
                // 绝不能 return plain：那会把“加密存储”变成事实上的明文存储。
                throw new SecretProtectionException("加密失败，已拒绝保存明文", ex);
            }
        }

        /// <summary>
        /// 解密。无前缀视为旧版明文直接原样返回；解不开（换了机器/换了用户/数据损坏）
        /// 则返回空串 —— 让调用方按「未登录」处理，而不是拿到一堆乱码去请求接口。
        /// </summary>
        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored))
                return "";
            if (!IsProtected(stored))
                return stored;   // 旧版明文，向后兼容

            try
            {
                string b64 = stored.Substring(Prefix.Length);
                byte[] enc = Convert.FromBase64String(b64);
                byte[] raw = UnprotectRaw(enc);
                return Encoding.UTF8.GetString(raw);
            }
            catch
            {
                // 解密失败：多半是配置文件被复制到了别的机器/用户
                return "";
            }
        }

        // ---------------- 平台实现 ----------------

#if NET8_0_OR_GREATER
        /// <summary>本机密钥文件路径（Linux/macOS）。</summary>
        private static string KeyFilePath
        {
            get
            {
                // 尊重 XDG：优先 $GEZI_CONFIG_DIR，其次 $XDG_CONFIG_HOME，兜底 ~/.config
                string root = Environment.GetEnvironmentVariable("GEZI_CONFIG_DIR");
                if (string.IsNullOrEmpty(root))
                {
                    string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                    root = string.IsNullOrEmpty(xdg)
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
                        : xdg;
                    root = Path.Combine(root, "GeZi");
                }
                return Path.Combine(root, "secret.key");
            }
        }

        private static readonly object KeyLock = new object();

        /// <summary>读取（必要时生成）本机 32 字节主密钥。</summary>
        private static byte[] GetOrCreateKey()
        {
            lock (KeyLock)
            {
                string path = KeyFilePath;

                // 🚨 文件存在就绝不覆盖：读不出来（AV 锁/权限/截断）时退回一个确定的
                // 备用密钥，既让新数据还能保存，也保留密钥文件供人工恢复；
                // 只有首次运行（文件不存在）才生成新密钥。
                bool exists;
                try { exists = File.Exists(path); }
                catch { exists = true; }
                if (exists)
                {
                    try
                    {
                        byte[] existing = File.ReadAllBytes(path);
                        if (existing != null && existing.Length >= 32)
                            return existing;
                    }
                    catch { /* 读不出来：下面统一按「密钥不可用」处理，不覆盖 */ }

                    try
                    {
                        DiagSink?.Invoke("[密钥] 本机密钥文件读不出来或长度不对，已退回备用密钥；"
                            + "既有密文仍会尝试解密，文件保留未删（" + path + "）");
                    }
                    catch { /* 诊断回调自己抛了也不能影响加解密 */ }

                    using (var sha = SHA256.Create())
                        return sha.ComputeHash(Entropy);
                }

                byte[] key = new byte[32];
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(key);

                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                File.WriteAllBytes(path, key);
                TrySetOwnerOnly(path);
                return key;
            }
        }

        /// <summary>把密钥文件权限收成 0600（Windows 上会抛异常，忽略即可）。</summary>
        private static void TrySetOwnerOnly(string path)
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // 某些文件系统（FAT/exFAT/网络盘）不支持 Unix 权限位 → 忽略
            }
        }

        /// <summary>AES-256-GCM：输出 nonce(12) + tag(16) + ciphertext。</summary>
        private static byte[] ProtectRaw(byte[] raw)
        {
            byte[] key = GetOrCreateKey();
            byte[] nonce = new byte[12];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(nonce);

            byte[] cipher = new byte[raw.Length];
            byte[] tag = new byte[16];
            using (var gcm = new AesGcm(key, 16))
                gcm.Encrypt(nonce, raw, cipher, tag, Entropy);

            byte[] outBuf = new byte[nonce.Length + tag.Length + cipher.Length];
            Buffer.BlockCopy(nonce, 0, outBuf, 0, nonce.Length);
            Buffer.BlockCopy(tag, 0, outBuf, nonce.Length, tag.Length);
            Buffer.BlockCopy(cipher, 0, outBuf, nonce.Length + tag.Length, cipher.Length);
            return outBuf;
        }

        private static byte[] UnprotectRaw(byte[] enc)
        {
            if (enc.Length < 12 + 16)
                throw new CryptographicException("密文长度不足");

            byte[] key = GetOrCreateKey();
            byte[] nonce = new byte[12];
            byte[] tag = new byte[16];
            byte[] cipher = new byte[enc.Length - 28];
            Buffer.BlockCopy(enc, 0, nonce, 0, 12);
            Buffer.BlockCopy(enc, 12, tag, 0, 16);
            Buffer.BlockCopy(enc, 28, cipher, 0, cipher.Length);

            byte[] raw = new byte[cipher.Length];
            using (var gcm = new AesGcm(key, 16))
                gcm.Decrypt(nonce, cipher, tag, raw, Entropy);
            return raw;
        }
#else
        private static byte[] ProtectRaw(byte[] raw)
            => ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);

        private static byte[] UnprotectRaw(byte[] enc)
            => ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser);
#endif
    }
}
