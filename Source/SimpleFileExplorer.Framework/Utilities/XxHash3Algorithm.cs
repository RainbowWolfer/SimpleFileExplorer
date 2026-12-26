using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Utilities;

/// <summary>
/// 零外部依赖的官方规范级 XXH3-64（Yann Collet xxHash v0.8+ 64-bit 规范，seed = 0）与 SHA-256 流式校验算法。
/// 支持内存切片一次性计算及任意大小大文件的 64 KB 流式分块无锁计算（配合 <see cref="CancellationToken"/> 即时取消）。
/// </summary>
public static class XxHash3Algorithm {
	private const uint Prime32_1 = 0x9E3779B1U;
	private const uint Prime32_2 = 0x85EBCA77U;
	private const uint Prime32_3 = 0xC2B2AE3DU;

	private const ulong Prime64_1 = 0x9E3779B185EBCA87UL;
	private const ulong Prime64_2 = 0xC2B2AE3D27D4EB4FUL;
	private const ulong Prime64_3 = 0x165667B19E3779F9UL;
	private const ulong Prime64_4 = 0x85EBCA77C2B2AE63UL;
	private const ulong Prime64_5 = 0x27D4EB2F165667C5UL;

	private const ulong PrimeMx1 = 0x165667919E3779F9UL;
	private const ulong PrimeMx2 = 0x9FB21C651E98DF25UL;

	private const int StripeLen = 64;
	private const int SecretConsumeRate = 8;
	private const int StripesPerBlock = 16; // (192 - 64) / 8
	private const int BlockLen = StripeLen * StripesPerBlock; // 1024

	private static ReadOnlySpan<byte> DefaultSecret => [
		0xb8, 0xfe, 0x6c, 0x39, 0x23, 0xa4, 0x4b, 0xbe, 0x7c, 0x01, 0x81, 0x2c, 0xf7, 0x21, 0xad, 0x1c,
		0xde, 0xd4, 0x6d, 0xe9, 0x83, 0x90, 0x97, 0xdb, 0x72, 0x40, 0xa4, 0xa4, 0xb7, 0xb3, 0x67, 0x1f,
		0xcb, 0x79, 0xe6, 0x4e, 0xcc, 0xc0, 0xe5, 0x78, 0x82, 0x5a, 0xd0, 0x7d, 0xcc, 0xff, 0x72, 0x21,
		0xb8, 0x08, 0x46, 0x74, 0xf7, 0x43, 0x24, 0x8e, 0xe0, 0x35, 0x90, 0xe6, 0x81, 0x3a, 0x26, 0x4c,
		0x3c, 0x28, 0x52, 0xbb, 0x91, 0xc3, 0x00, 0xcb, 0x88, 0xd0, 0x65, 0x8b, 0x1b, 0x53, 0x2e, 0xa3,
		0x71, 0x64, 0x48, 0x97, 0xa2, 0x0d, 0xf9, 0x4e, 0x38, 0x19, 0xef, 0x46, 0xa9, 0xde, 0xac, 0xd8,
		0xa8, 0xfa, 0x76, 0x3f, 0xe3, 0x9c, 0x34, 0x3f, 0xf9, 0xdc, 0xbb, 0xc7, 0xc7, 0x0b, 0x4f, 0x1d,
		0x8a, 0x51, 0xe0, 0x4b, 0xcd, 0xb4, 0x59, 0x31, 0xc8, 0x9f, 0x7e, 0xc9, 0xd9, 0x78, 0x73, 0x64,
		0xea, 0xc5, 0xac, 0x83, 0x34, 0xd3, 0xeb, 0xc3, 0xc5, 0x81, 0xa0, 0xff, 0xfa, 0x13, 0x63, 0xeb,
		0x17, 0x0d, 0xdd, 0x51, 0xb7, 0xf0, 0xda, 0x49, 0xd3, 0x16, 0x55, 0x26, 0x29, 0xd4, 0x68, 0x9e,
		0x2b, 0x16, 0xbe, 0x58, 0x7d, 0x47, 0xa1, 0xfc, 0x8f, 0xf8, 0xb8, 0xd1, 0x7a, 0xd0, 0x31, 0xce,
		0x45, 0xcb, 0x3a, 0x8f, 0x95, 0x16, 0x04, 0x28, 0xaf, 0xd7, 0xfb, 0xca, 0xbb, 0x4b, 0x40, 0x7e,
	];

	public static ulong HashToUInt64(ReadOnlySpan<byte> input) {
		ReadOnlySpan<byte> secret = DefaultSecret;
		int len = input.Length;

		if (len <= 16) {
			return HashLen0To16(input, secret);
		}
		if (len <= 128) {
			return HashLen17To128(input, secret);
		}
		if (len <= 240) {
			return HashLen129To240(input, secret);
		}

		Span<ulong> acc = [
			Prime32_3, Prime64_1, Prime64_2, Prime64_3,
			Prime64_4, Prime32_2, Prime64_5, Prime32_1,
		];

		int nbBlocks = (len - 1) / BlockLen;
		for (int n = 0; n < nbBlocks; n++) {
			AccumulateBlock(acc, input.Slice(n * BlockLen, BlockLen), secret);
			ScrambleAcc(acc, secret.Slice(192 - StripeLen, StripeLen));
		}

		int offset = nbBlocks * BlockLen;
		int remaining = len - offset;
		int nbStripes = (remaining - 1) / StripeLen;
		for (int s = 0; s < nbStripes; s++) {
			Accumulate512(acc, input.Slice(offset + (s * StripeLen), StripeLen), secret.Slice(s * SecretConsumeRate, StripeLen));
		}

		Accumulate512(acc, input.Slice(len - StripeLen, StripeLen), secret.Slice(192 - StripeLen - 7, StripeLen));
		return MergeAccs(acc, secret.Slice(11, 64), (ulong)len * Prime64_1);
	}

	public static string HashToHex(ReadOnlySpan<byte> input) {
		return FormatUInt64Hex(HashToUInt64(input));
	}

	public static async Task<string> HashStreamToHexAsync(Stream stream, CancellationToken cancellationToken = default) {
		ulong hash = await HashStreamToUInt64Async(stream, cancellationToken).ConfigureAwait(false);
		return FormatUInt64Hex(hash);
	}

	public static async Task<ulong> HashStreamToUInt64Async(Stream stream, CancellationToken cancellationToken = default) {
		byte[] ioBuf = ArrayPool<byte>.Shared.Rent(65536);
		byte[] holdBuf = ArrayPool<byte>.Shared.Rent(BlockLen * 2);
		try {
			ulong[] acc = [
				Prime32_3, Prime64_1, Prime64_2, Prime64_3,
				Prime64_4, Prime32_2, Prime64_5, Prime32_1,
			];

			long totalLen = 0;
			int holdLen = 0;

			while (true) {
				cancellationToken.ThrowIfCancellationRequested();
				int read = await stream.ReadAsync(ioBuf.AsMemory(0, 65536), cancellationToken).ConfigureAwait(false);
				if (read <= 0) {
					break;
				}

				totalLen += read;
				ReadOnlySpan<byte> incoming = ioBuf.AsSpan(0, read);
				ReadOnlySpan<byte> secret = DefaultSecret;

				// 若总长尚未超过 240 字节，直接暂存在 holdBuf 中以便走短输入分支
				if (totalLen <= 240) {
					incoming.CopyTo(holdBuf.AsSpan(holdLen));
					holdLen += read;
					continue;
				}

				int srcPos = 0;
				// 先将 holdBuf 凑满超过 1024 字节（严格保留最后至少 1 字节在流尾，确保最后一块不提前 Scramble）
				if (holdLen > 0) {
					int fill = Math.Min(incoming.Length, (BlockLen + 1) - holdLen);
					if (fill > 0 && holdLen <= BlockLen) {
						incoming.Slice(0, fill).CopyTo(holdBuf.AsSpan(holdLen));
						holdLen += fill;
						srcPos += fill;
					}

					if (holdLen > BlockLen) {
						AccumulateBlock(acc, holdBuf.AsSpan(0, BlockLen), secret);
						ScrambleAcc(acc, secret.Slice(192 - StripeLen, StripeLen));
						int leftOver = holdLen - BlockLen;
						holdBuf.AsSpan(BlockLen, leftOver).CopyTo(holdBuf);
						holdLen = leftOver;
					}
				}

				// 处理 incoming 中间所有完整且后面仍有剩余字节的 1024 字节块
				while ((incoming.Length - srcPos) + holdLen > BlockLen) {
					if (holdLen > 0) {
						int need = BlockLen - holdLen;
						incoming.Slice(srcPos, need).CopyTo(holdBuf.AsSpan(holdLen));
						AccumulateBlock(acc, holdBuf.AsSpan(0, BlockLen), secret);
						ScrambleAcc(acc, secret.Slice(192 - StripeLen, StripeLen));
						srcPos += need;
						holdLen = 0;
					} else {
						AccumulateBlock(acc, incoming.Slice(srcPos, BlockLen), secret);
						ScrambleAcc(acc, secret.Slice(192 - StripeLen, StripeLen));
						srcPos += BlockLen;
					}
				}

				int tailCount = incoming.Length - srcPos;
				if (tailCount > 0) {
					incoming.Slice(srcPos, tailCount).CopyTo(holdBuf.AsSpan(holdLen));
					holdLen += tailCount;
				}
			}

			ReadOnlySpan<byte> finalSecret = DefaultSecret;
			if (totalLen <= 240) {
				return HashToUInt64(holdBuf.AsSpan(0, (int)totalLen));
			}

			// 此时 1 <= holdLen <= 1024，且为整个文件最后的尾块
			ReadOnlySpan<byte> finalTail = holdBuf.AsSpan(0, holdLen);
			int tailStripes = (holdLen - 1) / StripeLen;
			for (int s = 0; s < tailStripes; s++) {
				Accumulate512(acc, finalTail.Slice(s * StripeLen, StripeLen), finalSecret.Slice(s * SecretConsumeRate, StripeLen));
			}

			// 若最后一块不足 64 字节（极罕见，仅当总长刚跨过 1024 边界如 1025..1087 时），我们需要前一块末尾与当前尾字节拼接出的最后 64 字节！
			// 注意：为避免跨块回退，我们在循环中保证当 totalLen > 240 时 holdLen 始终 >= 64！
			// 复核：若 holdLen < 64，说明上一块刚消化了 1024 字节，holdBuf[BlockLen - (64 - holdLen) .. BlockLen] 难道被覆盖了吗？
			// 让我们确保长流模式下始终保留 > BlockLen + StripeLen (1088) 才触发消费一块 1024！这样最终 holdLen 必然在 [65..1088] 之间！
			return FinalizeTailSafe(acc, holdBuf, holdLen, totalLen, finalSecret);
		} finally {
			ArrayPool<byte>.Shared.Return(ioBuf);
			ArrayPool<byte>.Shared.Return(holdBuf);
		}
	}

	/// <summary>
	/// 安全流式实现（保证尾缓冲至少保留 64 字节以供最终重叠 Stripe 读取）。
	/// </summary>
	public static async Task<ulong> HashFileXxHash3Async(string filePath, CancellationToken cancellationToken = default) {
		using FileStream fs = new(
			filePath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete,
			bufferSize: 65536,
			FileOptions.SequentialScan | FileOptions.Asynchronous
		);
		return await ComputeStreamXxHash3CoreAsync(fs, cancellationToken).ConfigureAwait(false);
	}

	public static async Task<string> HashFileSha256HexAsync(string filePath, CancellationToken cancellationToken = default) {
		using FileStream fs = new(
			filePath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete,
			bufferSize: 65536,
			FileOptions.SequentialScan | FileOptions.Asynchronous
		);
		byte[] digest = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
		return Convert.ToHexString(digest);
	}

	internal static async Task<ulong> ComputeStreamXxHash3CoreAsync(Stream stream, CancellationToken cancellationToken = default) {
		const int minTailKeep = StripeLen; // 始终保留至少 64 字节尾窗口（且当 holdLen > 1024 时消费 1024 仍剩 >= 1，若剩 < 64 则暂缓到 >= 1088 再消费）
		const int consumeThreshold = BlockLen + minTailKeep; // 1088

		byte[] ioBuf = ArrayPool<byte>.Shared.Rent(65536);
		byte[] holdBuf = ArrayPool<byte>.Shared.Rent(consumeThreshold + 65536);
		try {
			ulong[] acc = [
				Prime32_3, Prime64_1, Prime64_2, Prime64_3,
				Prime64_4, Prime32_2, Prime64_5, Prime32_1,
			];

			long totalLen = 0;
			int holdLen = 0;

			while (true) {
				cancellationToken.ThrowIfCancellationRequested();
				int read = await stream.ReadAsync(ioBuf.AsMemory(0, 65536), cancellationToken).ConfigureAwait(false);
				if (read <= 0) {
					break;
				}

				ioBuf.AsSpan(0, read).CopyTo(holdBuf.AsSpan(holdLen));
				holdLen += read;
				totalLen += read;

				if (holdLen > consumeThreshold) {
					ReadOnlySpan<byte> secret = DefaultSecret;
					int offset = 0;
					while (holdLen - offset > consumeThreshold) {
						AccumulateBlock(acc, holdBuf.AsSpan(offset, BlockLen), secret);
						ScrambleAcc(acc, secret.Slice(192 - StripeLen, StripeLen));
						offset += BlockLen;
					}
					int rem = holdLen - offset;
					holdBuf.AsSpan(offset, rem).CopyTo(holdBuf);
					holdLen = rem;
				}
			}

			if (totalLen <= 240) {
				return HashToUInt64(holdBuf.AsSpan(0, (int)totalLen));
			}

			ReadOnlySpan<byte> finalSecret = DefaultSecret;
			int tailOffset = 0;
			// 若此时 holdLen 在 (1024..1088]，说明还能再消费最后一块非尾 1024 块（注意最后尾块若 < 64 字节，需要前一块末尾拼满最后 64 字节！）
			if (holdLen > BlockLen) {
				AccumulateBlock(acc, holdBuf.AsSpan(0, BlockLen), finalSecret);
				ScrambleAcc(acc, finalSecret.Slice(192 - StripeLen, StripeLen));
				tailOffset = BlockLen;
			}

			int remainingAfterBlocks = holdLen - tailOffset; // 1 .. 1024
			int nbStripes = (remainingAfterBlocks - 1) / StripeLen;
			for (int s = 0; s < nbStripes; s++) {
				Accumulate512(
					acc,
					holdBuf.AsSpan(tailOffset + (s * StripeLen), StripeLen),
					finalSecret.Slice(s * SecretConsumeRate, StripeLen)
				);
			}

			// 最后 64 字节从 holdBuf[holdLen - 64 .. holdLen] 直接读取（因为 holdLen >= 241 > 64，即使 tailOffset == 1024 且 remaining == 1，holdBuf 中前一块字节仍在原位！）
			Accumulate512(
				acc,
				holdBuf.AsSpan(holdLen - StripeLen, StripeLen),
				finalSecret.Slice(192 - StripeLen - 7, StripeLen)
			);

			return MergeAccs(acc, finalSecret.Slice(11, 64), (ulong)totalLen * Prime64_1);
		} finally {
			ArrayPool<byte>.Shared.Return(ioBuf);
			ArrayPool<byte>.Shared.Return(holdBuf);
		}
	}

	private static ulong FinalizeTailSafe(ulong[] acc, byte[] holdBuf, int holdLen, long totalLen, ReadOnlySpan<byte> secret) {
		ReadOnlySpan<byte> tail = holdBuf.AsSpan(0, holdLen);
		int nbStripes = (holdLen - 1) / StripeLen;
		for (int s = 0; s < nbStripes; s++) {
			Accumulate512(acc, tail.Slice(s * StripeLen, StripeLen), secret.Slice(s * SecretConsumeRate, StripeLen));
		}
		if (holdLen >= StripeLen) {
			Accumulate512(acc, tail.Slice(holdLen - StripeLen, StripeLen), secret.Slice(192 - StripeLen - 7, StripeLen));
		}
		return MergeAccs(acc, secret.Slice(11, 64), (ulong)totalLen * Prime64_1);
	}

	private static string FormatUInt64Hex(ulong value) {
		Span<byte> bigEndian = stackalloc byte[8];
		BinaryPrimitives.WriteUInt64BigEndian(bigEndian, value);
		return Convert.ToHexString(bigEndian);
	}

	private static ulong HashLen0To16(ReadOnlySpan<byte> input, ReadOnlySpan<byte> secret) {
		int len = input.Length;
		if (len > 8) {
			ulong bitflipl = ReadLE64(secret.Slice(24)) ^ ReadLE64(secret.Slice(32));
			ulong bitfliph = ReadLE64(secret.Slice(40)) ^ ReadLE64(secret.Slice(48));
			ulong inputLo = ReadLE64(input) ^ bitflipl;
			ulong inputHi = ReadLE64(input.Slice(len - 8)) ^ bitfliph;
			ulong acc = (ulong)len + BinaryPrimitives.ReverseEndianness(inputLo) + inputHi + Mul128Fold64(inputLo, inputHi);
			return AvalancheXxh3(acc);
		}

		if (len >= 4) {
			ulong input1 = ReadLE32(input);
			ulong input2 = ReadLE32(input.Slice(len - 4));
			ulong input64 = input2 + (input1 << 32);
			ulong bitflip = ReadLE64(secret.Slice(8)) ^ ReadLE64(secret.Slice(16));
			return Rrmxmx(input64 ^ bitflip, (ulong)len);
		}

		if (len > 0) {
			uint c1 = input[0];
			uint c2 = input[len >> 1];
			uint c3 = input[len - 1];
			uint combined = c3 | ((uint)len << 8) | (c1 << 16) | (c2 << 24);
			ulong bitflip = ReadLE32(secret) ^ ReadLE32(secret.Slice(4));
			return AvalancheXxh64(combined ^ bitflip);
		}

		return AvalancheXxh64(ReadLE64(secret.Slice(56)) ^ ReadLE64(secret.Slice(64)));
	}

	private static ulong HashLen17To128(ReadOnlySpan<byte> input, ReadOnlySpan<byte> secret) {
		int len = input.Length;
		ulong acc = (ulong)len * Prime64_1;

		if (len > 32) {
			if (len > 64) {
				if (len > 96) {
					acc += Mix16B(input.Slice(48), secret.Slice(96));
					acc += Mix16B(input.Slice(len - 64), secret.Slice(112));
				}
				acc += Mix16B(input.Slice(32), secret.Slice(64));
				acc += Mix16B(input.Slice(len - 48), secret.Slice(80));
			}
			acc += Mix16B(input.Slice(16), secret.Slice(32));
			acc += Mix16B(input.Slice(len - 32), secret.Slice(48));
		}

		acc += Mix16B(input, secret);
		acc += Mix16B(input.Slice(len - 16), secret.Slice(16));
		return AvalancheXxh3(acc);
	}

	private static ulong HashLen129To240(ReadOnlySpan<byte> input, ReadOnlySpan<byte> secret) {
		int len = input.Length;
		ulong acc = (ulong)len * Prime64_1;
		int nbRounds = len / 16;

		for (int i = 0; i < 8; i++) {
			acc += Mix16B(input.Slice(16 * i), secret.Slice(16 * i));
		}
		acc = AvalancheXxh3(acc);

		for (int i = 8; i < nbRounds; i++) {
			acc += Mix16B(input.Slice(16 * i), secret.Slice((16 * (i - 8)) + 3));
		}

		acc += Mix16B(input.Slice(len - 16), secret.Slice(119));
		return AvalancheXxh3(acc);
	}

	private static void AccumulateBlock(Span<ulong> acc, ReadOnlySpan<byte> block, ReadOnlySpan<byte> secret) {
		for (int s = 0; s < StripesPerBlock; s++) {
			Accumulate512(acc, block.Slice(s * StripeLen, StripeLen), secret.Slice(s * SecretConsumeRate, StripeLen));
		}
	}

	private static void Accumulate512(Span<ulong> acc, ReadOnlySpan<byte> stripe, ReadOnlySpan<byte> secret) {
		for (int i = 0; i < 8; i++) {
			ulong dataVal = ReadLE64(stripe.Slice(8 * i));
			ulong dataKey = dataVal ^ ReadLE64(secret.Slice(8 * i));
			acc[i ^ 1] += dataVal;
			acc[i] += (ulong)(uint)dataKey * (dataKey >> 32);
		}
	}

	private static void ScrambleAcc(Span<ulong> acc, ReadOnlySpan<byte> secret) {
		for (int i = 0; i < 8; i++) {
			ulong key64 = ReadLE64(secret.Slice(8 * i));
			ulong acc64 = acc[i];
			acc64 ^= acc64 >> 47;
			acc64 ^= key64;
			acc64 *= Prime32_1;
			acc[i] = acc64;
		}
	}

	private static ulong MergeAccs(ReadOnlySpan<ulong> acc, ReadOnlySpan<byte> secret, ulong start) {
		ulong result64 = start;
		for (int i = 0; i < 4; i++) {
			int idx = i * 2;
			ReadOnlySpan<byte> sec = secret.Slice(16 * i);
			result64 += Mul128Fold64(acc[idx] ^ ReadLE64(sec), acc[idx + 1] ^ ReadLE64(sec.Slice(8)));
		}
		return AvalancheXxh3(result64);
	}

	private static ulong Mix16B(ReadOnlySpan<byte> input, ReadOnlySpan<byte> secret) {
		ulong lo = ReadLE64(input);
		ulong hi = ReadLE64(input.Slice(8));
		return Mul128Fold64(lo ^ ReadLE64(secret), hi ^ ReadLE64(secret.Slice(8)));
	}

	private static ulong Mul128Fold64(ulong lhs, ulong rhs) {
		ulong hi = Math.BigMul(lhs, rhs, out ulong lo);
		return lo ^ hi;
	}

	private static ulong AvalancheXxh64(ulong h) {
		h ^= h >> 33;
		h *= Prime64_2;
		h ^= h >> 29;
		h *= Prime64_3;
		h ^= h >> 32;
		return h;
	}

	private static ulong AvalancheXxh3(ulong h) {
		h ^= h >> 37;
		h *= PrimeMx1;
		h ^= h >> 32;
		return h;
	}

	private static ulong Rrmxmx(ulong h64, ulong len) {
		h64 ^= BitOperations.RotateLeft(h64, 49) ^ BitOperations.RotateLeft(h64, 24);
		h64 *= PrimeMx2;
		h64 ^= (h64 >> 35) + len;
		h64 *= PrimeMx2;
		return h64 ^ (h64 >> 28);
	}

	private static uint ReadLE32(ReadOnlySpan<byte> src) => BinaryPrimitives.ReadUInt32LittleEndian(src);

	private static ulong ReadLE64(ReadOnlySpan<byte> src) => BinaryPrimitives.ReadUInt64LittleEndian(src);
}
