// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

// The fixed-width SIMD instructions' stack signatures. Each operand is a character: v (v128),
// i (i32), l (i64), f (f32), d (f64), or a (the address type of the instruction's memory).
internal static class WasmSimdOperations
{
    private static readonly (string Inputs, string Outputs)?[] Signatures = Build();

    public static (string Inputs, string Outputs)? Signature(uint op) =>
        op < Signatures.Length ? Signatures[op] : null;

    private static (string, string)?[] Build()
    {
        var table = new (string, string)?[256];
        void Set(int from, int to, string inputs, string outputs)
        {
            for (var op = from; op <= to; op++)
                table[op] = (inputs, outputs);
        }

        Set(0, 10, "a", "v");
        Set(11, 11, "av", "");
        Set(12, 12, "", "v");
        Set(13, 14, "vv", "v");
        Set(15, 17, "i", "v");
        Set(18, 18, "l", "v");
        Set(19, 19, "f", "v");
        Set(20, 20, "d", "v");
        Set(21, 22, "v", "i");
        Set(23, 23, "vi", "v");
        Set(24, 25, "v", "i");
        Set(26, 26, "vi", "v");
        Set(27, 27, "v", "i");
        Set(28, 28, "vi", "v");
        Set(29, 29, "v", "l");
        Set(30, 30, "vl", "v");
        Set(31, 31, "v", "f");
        Set(32, 32, "vf", "v");
        Set(33, 33, "v", "d");
        Set(34, 34, "vd", "v");
        Set(35, 76, "vv", "v");
        Set(77, 77, "v", "v");
        Set(78, 81, "vv", "v");
        Set(82, 82, "vvv", "v");
        Set(83, 83, "v", "i");
        Set(84, 87, "av", "v");
        Set(88, 91, "av", "");
        Set(92, 93, "a", "v");
        Set(94, 98, "v", "v");
        Set(99, 100, "v", "i");
        Set(101, 102, "vv", "v");
        Set(103, 106, "v", "v");
        Set(107, 109, "vi", "v");
        Set(110, 115, "vv", "v");
        Set(116, 117, "v", "v");
        Set(118, 121, "vv", "v");
        Set(122, 122, "v", "v");
        Set(123, 123, "vv", "v");
        Set(124, 129, "v", "v");
        Set(130, 130, "vv", "v");
        Set(131, 132, "v", "i");
        Set(133, 134, "vv", "v");
        Set(135, 138, "v", "v");
        Set(139, 141, "vi", "v");
        Set(142, 147, "vv", "v");
        Set(148, 148, "v", "v");
        Set(149, 153, "vv", "v");
        Set(155, 159, "vv", "v");
        Set(160, 161, "v", "v");
        Set(163, 164, "v", "i");
        Set(167, 170, "v", "v");
        Set(171, 173, "vi", "v");
        Set(174, 174, "vv", "v");
        Set(177, 177, "vv", "v");
        Set(181, 186, "vv", "v");
        Set(188, 191, "vv", "v");
        Set(192, 193, "v", "v");
        Set(195, 196, "v", "i");
        Set(199, 202, "v", "v");
        Set(203, 205, "vi", "v");
        Set(206, 206, "vv", "v");
        Set(209, 209, "vv", "v");
        Set(213, 223, "vv", "v");
        Set(224, 225, "v", "v");
        Set(227, 227, "v", "v");
        Set(228, 235, "vv", "v");
        Set(236, 237, "v", "v");
        Set(239, 239, "v", "v");
        Set(240, 247, "vv", "v");
        Set(248, 255, "v", "v");
        return table;
    }
}
