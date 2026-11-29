// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

// Every value depends on the argument count, which the optimizer cannot know, and every result is
// printed, so neither the vector code nor the handlers can be folded or removed.
internal static class Program
{
    private static int Main(string[] args)
    {
        var seed = args.Length + 3;
        var failures = 0;

        var ints = Vector128.Create(seed, seed * 2, seed * 3, seed * 4);
        var products = Multiply(ints, Vector128.Create(7, -5, 11, -13));
        Console.WriteLine($"int32x4 products: {Format(products)} sum={Vector128.Sum(products)}");

        var floats = Vector128.Create(seed + 0.5f, seed - 0.25f, seed * 1.5f, -seed);
        var scaled = Scale(floats, 2.5f);
        Console.WriteLine($"float32x4 scaled: {Format(scaled)} max={Vector128.Max(scaled, floats).GetElement(3)}");

        var bytes = new byte[64];
        for (var index = 0; index < bytes.Length; index++)
            bytes[index] = (byte)((index * 37 + seed) & 0xFF);
        Console.WriteLine($"byte checksum: {Checksum(bytes)}");
        Console.WriteLine($"lane mask: {Vector128.ExtractMostSignificantBits(Vector128.LessThan(products, Vector128<int>.Zero))}");

        Console.WriteLine($"normal path: {Divide(seed * 10, seed)}");
        Console.WriteLine($"thrown path: {Divide(seed, seed - 3 - args.Length)}");
        Console.WriteLine($"filtered: {Filtered(seed)}");
        Console.WriteLine($"finally: {WithFinally(seed, false)} {WithFinally(seed, true)}");
        try
        {
            Rethrow(seed);
            failures++;
        }
        catch (InvalidOperationException exception)
        {
            Console.WriteLine($"rethrown: {exception.Message}");
        }

        Console.WriteLine(failures == 0 ? "done" : "failed");
        return failures;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> Multiply(Vector128<int> left, Vector128<int> right) =>
        (left * right) + Vector128.Shuffle(left, Vector128.Create(3, 2, 1, 0));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<float> Scale(Vector128<float> value, float factor) =>
        Vector128.Abs(value * factor) - Vector128.Create(1f);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Checksum(byte[] bytes)
    {
        var total = Vector128<uint>.Zero;
        for (var offset = 0; offset < bytes.Length; offset += 16)
        {
            var chunk = Vector128.Create(bytes, offset);
            var (low, high) = Vector128.Widen(chunk);
            var (a, b) = Vector128.Widen(low);
            var (c, d) = Vector128.Widen(high);
            total += (a ^ b) + (c | d);
        }
        return Vector128.Sum(total);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Divide(int dividend, int divisor)
    {
        try
        {
            return (dividend / divisor).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (DivideByZeroException)
        {
            return "caught DivideByZeroException";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Filtered(int seed)
    {
        try
        {
            throw new ArgumentException("bad", "seed" + seed);
        }
        catch (ArgumentException exception) when (exception.ParamName == "seed" + seed)
        {
            return "caught " + exception.ParamName;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WithFinally(int seed, bool fail)
    {
        var count = seed;
        try
        {
            try
            {
                if (fail)
                    throw new FormatException();
                count += 10;
            }
            finally
            {
                count *= 2;
            }
        }
        catch (FormatException)
        {
            count += 1;
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Rethrow(int seed)
    {
        try
        {
            throw new InvalidOperationException("inner " + seed);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
    }

    private static string Format<T>(Vector128<T> value) => value.ToString();
}