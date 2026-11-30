// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NetWasm.Compiler.ComponentModel.WasiPreview1;

/// <summary>A function the linked program imports, with the signature it imports it at.</summary>
internal sealed record WasiPreview1AppImport(string Module, string Name, WasiPreview1FunctionType Type)
{
    public string Field => Module + "#" + Name;
}

/// <summary>
/// Builds the adapter that serves a linked program's WASI 0.3 imports with WASI Preview 1
/// calls. The program's imports are first renamed to the adapter's exports; merging the two
/// then leaves only <c>wasi_snapshot_preview1</c> imports. The adapter is synchronous: every
/// stream and future operation completes at once, so the program never has to wait.
/// </summary>
internal static partial class WasiPreview1Adapter
{
    public const string AppModule = "netwasm:app";
    public const string AdapterModule = "netwasm:wasip1";
    public const string StartExport = "_start";
    public const string MemoryExport = "cm32p2_memory";

    private const string Realloc = "cm32p2_realloc";
    private const string Initialize = "cm32p2_initialize";
    private const string Run = "cm32p2|wasi:cli/run@0.3|run";

    /// <summary>Points every function import of <paramref name="module"/> at the adapter.</summary>
    public static (byte[] Module, IReadOnlyList<WasiPreview1AppImport> Imports) RenameImports(byte[] module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var reader = new WasiPreview1Reader(module, 8, module.Length);
        var output = new WasiPreview1Writer().Bytes(module.AsSpan(0, Math.Min(8, module.Length)));
        var types = new List<WasiPreview1FunctionType>();
        var imports = new List<WasiPreview1AppImport>();
        var other = new List<string>();
        while (!reader.AtEnd)
        {
            var id = reader.Byte();
            var size = checked((int)reader.U32());
            var start = reader.Position;
            var section = new WasiPreview1Reader(module, start, start + size);
            reader.Span(size);
            if (id == 1)
            {
                var count = section.U32();
                for (var index = 0u; index < count; index++)
                {
                    types.Add(WasiPreview1FunctionType.Read(section));
                }
            }
            if (id != 2)
            {
                output.Section(id, new WasiPreview1Writer().Bytes(module.AsSpan(start, size)));
                continue;
            }
            var payload = new WasiPreview1Writer();
            var entries = section.U32();
            payload.U32(entries);
            for (var index = 0u; index < entries; index++)
            {
                var importModule = section.Name();
                var name = section.Name();
                var kind = section.Byte();
                if (kind != WasiPreview1Import.Function)
                {
                    other.Add($"'{importModule}' '{name}'");
                    break;
                }
                var type = section.U32();
                if (type >= types.Count)
                {
                    throw WasiPreview1Reader.Invalid("module imports a function of a type it does not define");
                }
                var import = new WasiPreview1AppImport(importModule, name, types[(int)type]);
                imports.Add(import);
                payload.Name(AdapterModule).Name(import.Field).Byte(kind).U32(type);
            }
            output.Section(id, payload);
        }
        if (other.Count > 0)
        {
            throw ComponentException.Invalid(
                "WASI Preview 1 output supports only function imports, but the program imports " +
                string.Join(", ", other));
        }
        return (output.ToArray(), imports);
    }

    /// <summary>The adapter module, in the text format, serving <paramref name="imports"/>.</summary>
    public static string Text(IReadOnlyList<WasiPreview1AppImport> imports)
    {
        ArgumentNullException.ThrowIfNull(imports);
        var functions = new StringBuilder();
        var unsupported = new List<string>();
        foreach (var import in imports)
        {
            var implementation = Implement(import);
            if (implementation is null)
            {
                unsupported.Add($"'{import.Module}' '{import.Name}'");
                continue;
            }
            functions.Append("  (func (export ").Append(Quote(import.Field)).Append(')');
            AppendSignature(functions, import.Type);
            functions.Append('\n').Append(implementation).Append(")\n");
        }
        if (unsupported.Count > 0)
        {
            throw ComponentException.Invalid(
                "WASI Preview 1 output cannot serve these WASI 0.3 imports of the program: " +
                string.Join(", ", unsupported) +
                ". Remove the code that uses them, or build a WASI component instead.");
        }
        return Prelude + functions + ")\n";
    }

    private static void AppendSignature(StringBuilder text, WasiPreview1FunctionType type)
    {
        if (type.Parameters.Length > 0)
        {
            text.Append(" (param");
            foreach (var parameter in type.Parameters)
            {
                text.Append(' ').Append(WasiPreview1ValueTypes.Text(parameter));
            }
            text.Append(')');
        }
        if (type.Results.Length > 0)
        {
            text.Append(" (result");
            foreach (var result in type.Results)
            {
                text.Append(' ').Append(WasiPreview1ValueTypes.Text(result));
            }
            text.Append(')');
        }
    }

    private static string Quote(string value)
    {
        var text = new StringBuilder("\"");
        foreach (var item in Encoding.UTF8.GetBytes(value))
        {
            if (item is >= 0x20 and < 0x7F && item != '"' && item != '\\')
            {
                text.Append((char)item);
            }
            else
            {
                text.Append('\\').Append(item.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        return text.Append('"').ToString();
    }

    [GeneratedRegex(@"^(?:cm32p2\|)?(?<interface>[a-z0-9-]+:[a-z0-9-]+/[a-z0-9-]+)@0\.3(?:\.\d+)?$")]
    private static partial Regex InterfacePattern();

    [GeneratedRegex(@"^(?:\[async-lower\])?\[(?<operation>(?:stream|future)-[a-z-]+)-\d+\]")]
    private static partial Regex BuiltInPattern();

    // The body of the function that serves the import, or null when the adapter cannot serve it.
    private static string? Implement(WasiPreview1AppImport import)
    {
        var signature = new StringBuilder();
        AppendSignature(signature, import.Type);
        var actual = signature.ToString().Trim();
        string? Expect(string expected, string body) => actual == expected ? body : null;

        if (import.Module == "$root")
        {
            return import.Name switch
            {
                "[waitable-set-new]" => Expect("(result i32)", "    i32.const 1"),
                "[waitable-join]" => Expect("(param i32 i32)", "    nop"),
                "[waitable-set-drop]" or "[subtask-drop]" => Expect("(param i32)", "    nop"),
                "[waitable-set-poll]" => Expect("(param i32 i32) (result i32)", "    i32.const 0"),
                "[waitable-set-wait]" => Expect("(param i32 i32) (result i32)", "    unreachable"),
                "[thread-yield]" => Expect("(result i32)", "    i32.const 0"),
                "[backpressure-inc]" or "[backpressure-dec]" => Expect("", "    nop"),
                "[subtask-cancel]" => Expect("(param i32) (result i32)", "    i32.const 2"),
                "[context-get-0]" => Expect("(result i32)", "    global.get $context"),
                "[context-set-0]" => Expect("(param i32)", "    local.get 0\n    global.set $context"),
                _ => null,
            };
        }

        var match = InterfacePattern().Match(import.Module);
        if (!match.Success)
        {
            return null;
        }
        var face = match.Groups["interface"].Value;
        if (face.StartsWith("wasi:filesystem/types", StringComparison.Ordinal))
        {
            // With no preopened directories the program holds no descriptor, so nothing
            // can reach these.
            return "    unreachable";
        }
        if (import.Name.StartsWith("[resource-drop]", StringComparison.Ordinal))
        {
            return face.StartsWith("wasi:cli/", StringComparison.Ordinal)
                ? Expect("(param i32)", "    nop")
                : null;
        }
        var builtIn = BuiltInPattern().Match(import.Name);
        if (builtIn.Success)
        {
            return face is "wasi:cli/stdout" or "wasi:cli/stderr" or "wasi:cli/stdin"
                ? StreamBuiltIn(builtIn.Groups["operation"].Value, Expect)
                : null;
        }
        return (face, import.Name) switch
        {
            ("wasi:cli/environment", "get-arguments") => Expect("(param i32)", Arguments),
            ("wasi:cli/environment", "get-environment") => Expect("(param i32)", Environment),
            ("wasi:cli/environment", "get-initial-cwd") => Expect("(param i32)", NoneAt0),
            ("wasi:cli/stdout", "write-via-stream") => Expect("(param i32) (result i32)", WriteViaStream("$stdout")),
            ("wasi:cli/stderr", "write-via-stream") => Expect("(param i32) (result i32)", WriteViaStream("$stderr")),
            ("wasi:cli/stdin", "read-via-stream") => Expect("(param i32)", ReadViaStream),
            ("wasi:cli/terminal-stdin", "get-terminal-stdin") or
            ("wasi:cli/terminal-stdout", "get-terminal-stdout") or
            ("wasi:cli/terminal-stderr", "get-terminal-stderr") => Expect("(param i32)", NoneAt0),
            ("wasi:cli/exit", "exit") => Expect("(param i32)",
                "    i32.const 1\n    i32.const 0\n    local.get 0\n    select\n    call $proc_exit\n    unreachable"),
            ("wasi:cli/exit", "exit-with-code") => Expect("(param i32)",
                "    local.get 0\n    i32.const 255\n    i32.and\n    call $proc_exit\n    unreachable"),
            ("wasi:clocks/monotonic-clock", "now") => Expect("(result i64)",
                "    i32.const 1\n    i64.const 1\n    call $scratch\n    call $clock_time_get\n    drop\n" +
                "    call $scratch\n    i64.load"),
            ("wasi:clocks/monotonic-clock", "[async-lower]wait-for") => Expect("(param i64) (result i32)", WaitFor),
            ("wasi:clocks/system-clock", "now") => Expect("(param i32)", SystemNow),
            ("wasi:random/random", "get-random-u64") => Expect("(result i64)",
                "    call $scratch\n    i32.const 8\n    call $random_get\n    drop\n    call $scratch\n    i64.load"),
            ("wasi:random/random", "get-random-bytes") => Expect("(param i64 i32)", RandomBytes),
            ("wasi:filesystem/preopens", "get-directories") => Expect("(param i32)",
                "    local.get 0\n    i64.const 0\n    i64.store"),
            _ => null,
        };
    }

    private static string? StreamBuiltIn(string operation, Func<string, string, string?> expect) => operation switch
    {
        "stream-new" => expect("(result i64)",
            "    global.get $next\n    i64.extend_i32_u\n    global.get $next\n    i32.const 1\n    i32.add\n" +
            "    i64.extend_i32_u\n    i64.const 32\n    i64.shl\n    i64.or\n" +
            "    global.get $next\n    i32.const 2\n    i32.add\n    global.set $next"),
        "stream-write" => expect("(param i32 i32 i32) (result i32)", StreamWrite),
        "stream-read" => expect("(param i32 i32 i32) (result i32)", StreamRead),
        "future-read" => expect("(param i32 i32) (result i32)",
            "    local.get 1\n    i32.const 0\n    i32.store8\n    i32.const 0"),
        "stream-drop-writable" or "stream-drop-readable" or "future-drop-readable" or "future-drop-writable" =>
            expect("(param i32)", "    nop"),
        _ => null,
    };

    private static string WriteViaStream(string stream) =>
        $"    local.get 0\n    i32.const 1\n    i32.add\n    global.set {stream}\n" +
        "    global.get $next\n    global.get $next\n    i32.const 1\n    i32.add\n    global.set $next";

    // The program writes stdout and stderr through the writable ends write-via-stream bound.
    private const string StreamWrite = """
            (local $fd i32)
            i32.const 2
            i32.const 1
            local.get 0
            global.get $stderr
            i32.eq
            select
            local.set $fd
            local.get 0
            global.get $stderr
            i32.ne
            local.get 0
            global.get $stdout
            i32.ne
            i32.and
            if
              i32.const 1
              return
            end
            local.get $fd
            local.get 1
            local.get 2
            call $write_all
            if
              i32.const 1
              return
            end
            local.get 2
            i32.const 4
            i32.shl
        """;

    // Reads whatever stdin has; end of input or an error drops the stream.
    private const string StreamRead = """
            (local $s i32)
            local.get 0
            global.get $stdin
            i32.ne
            if
              i32.const 1
              return
            end
            call $scratch
            local.tee $s
            local.get 1
            i32.store
            local.get $s
            local.get 2
            i32.store offset=4
            i32.const 0
            local.get $s
            i32.const 1
            local.get $s
            i32.const 8
            i32.add
            call $fd_read
            if
              i32.const 1
              return
            end
            local.get $s
            i32.load offset=8
            i32.eqz
            if
              i32.const 1
              return
            end
            local.get $s
            i32.load offset=8
            i32.const 4
            i32.shl
        """;

    private const string ReadViaStream = """
            local.get 0
            global.get $next
            global.set $stdin
            global.get $stdin
            i32.store
            local.get 0
            global.get $next
            i32.const 1
            i32.add
            i32.store offset=4
            global.get $next
            i32.const 2
            i32.add
            global.set $next
        """;

    private const string NoneAt0 = "    local.get 0\n    i32.const 0\n    i32.store8";

    // Sleeps for the duration in nanoseconds with one relative monotonic clock subscription,
    // then reports the call as returned. An engine without poll_oneoff (WAMR on Windows answers
    // ENOSYS) waits on the monotonic clock instead.
    private const string WaitFor = """
            (local $s i32) (local $start i64)
            local.get 0
            i64.const 0
            i64.le_s
            if
              i32.const 2
              return
            end
            call $scratch
            local.tee $s
            i32.const 0
            i32.const 48
            memory.fill
            i32.const 1
            i64.const 1
            local.get $s
            i32.const 88
            i32.add
            call $clock_time_get
            drop
            local.get $s
            i64.load offset=88
            local.set $start
            local.get $s
            i32.const 1
            i32.store offset=16
            local.get $s
            local.get 0
            i64.store offset=24
            local.get $s
            local.get $s
            i32.const 48
            i32.add
            i32.const 1
            local.get $s
            i32.const 80
            i32.add
            call $poll_oneoff
            if
              loop $spin
                i32.const 1
                i64.const 1
                local.get $s
                i32.const 88
                i32.add
                call $clock_time_get
                if
                  i32.const 2
                  return
                end
                local.get $s
                i64.load offset=88
                local.get $start
                i64.sub
                local.get 0
                i64.lt_u
                br_if $spin
              end
            end
            i32.const 2
        """;

    private const string SystemNow = """
            (local $t i64)
            i32.const 0
            i64.const 1
            call $scratch
            call $clock_time_get
            drop
            call $scratch
            i64.load
            local.set $t
            local.get 0
            local.get $t
            i64.const 1000000000
            i64.div_u
            i64.store
            local.get 0
            local.get $t
            i64.const 1000000000
            i64.rem_u
            i32.wrap_i64
            i32.store offset=8
        """;

    private const string RandomBytes = """
            (local $n i32) (local $p i32)
            local.get 0
            i32.wrap_i64
            local.set $n
            local.get $n
            call $alloc_bytes
            local.tee $p
            local.get $n
            call $random_get
            drop
            local.get 1
            local.get $p
            i32.store
            local.get 1
            local.get $n
            i32.store offset=4
        """;

    private const string Arguments = """
            (local $s i32) (local $count i32) (local $pointers i32) (local $list i32) (local $i i32)
            (local $string i32) (local $length i32)
            call $scratch
            local.tee $s
            local.get $s
            i32.const 4
            i32.add
            call $args_sizes_get
            drop
            local.get $s
            i32.load
            local.set $count
            local.get $count
            call $alloc_words
            local.set $pointers
            local.get $pointers
            local.get $s
            i32.load offset=4
            call $alloc_bytes
            call $args_get
            drop
            local.get $count
            i32.const 1
            i32.shl
            call $alloc_words
            local.set $list
            block $done
              loop $next
                local.get $i
                local.get $count
                i32.ge_u
                br_if $done
                local.get $pointers
                local.get $i
                i32.const 2
                i32.shl
                i32.add
                i32.load
                local.tee $string
                call $strlen
                local.set $length
                local.get $list
                local.get $i
                i32.const 3
                i32.shl
                i32.add
                local.get $string
                local.get $length
                call $copy_string
                i64.store
                local.get $i
                i32.const 1
                i32.add
                local.set $i
                br $next
              end
            end
            local.get 0
            local.get $list
            i32.store
            local.get 0
            local.get $count
            i32.store offset=4
        """;

    private const string Environment = """
            (local $s i32) (local $count i32) (local $pointers i32) (local $list i32) (local $i i32)
            (local $string i32) (local $length i32) (local $key i32) (local $entry i32)
            call $scratch
            local.tee $s
            local.get $s
            i32.const 4
            i32.add
            call $environ_sizes_get
            drop
            local.get $s
            i32.load
            local.set $count
            local.get $count
            call $alloc_words
            local.set $pointers
            local.get $pointers
            local.get $s
            i32.load offset=4
            call $alloc_bytes
            call $environ_get
            drop
            local.get $count
            i32.const 2
            i32.shl
            call $alloc_words
            local.set $list
            block $done
              loop $next
                local.get $i
                local.get $count
                i32.ge_u
                br_if $done
                local.get $pointers
                local.get $i
                i32.const 2
                i32.shl
                i32.add
                i32.load
                local.tee $string
                call $strlen
                local.set $length
                i32.const 0
                local.set $key
                block $found
                  loop $scan
                    local.get $key
                    local.get $length
                    i32.ge_u
                    br_if $found
                    local.get $string
                    local.get $key
                    i32.add
                    i32.load8_u
                    i32.const 61
                    i32.eq
                    br_if $found
                    local.get $key
                    i32.const 1
                    i32.add
                    local.set $key
                    br $scan
                  end
                end
                local.get $list
                local.get $i
                i32.const 4
                i32.shl
                i32.add
                local.tee $entry
                local.get $string
                local.get $key
                call $copy_string
                i64.store
                local.get $entry
                local.get $string
                local.get $key
                i32.const 1
                i32.add
                local.get $length
                call $min
                local.tee $key
                i32.add
                local.get $length
                local.get $key
                i32.sub
                call $copy_string
                i64.store offset=8
                local.get $i
                i32.const 1
                i32.add
                local.set $i
                br $next
              end
            end
            local.get 0
            local.get $list
            i32.store
            local.get 0
            local.get $count
            i32.store offset=4
        """;

    private const string Prelude = $$"""
        (module
          (import "wasi_snapshot_preview1" "fd_write" (func $fd_write (param i32 i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_read" (func $fd_read (param i32 i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "args_sizes_get" (func $args_sizes_get (param i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "args_get" (func $args_get (param i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "environ_sizes_get" (func $environ_sizes_get (param i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "environ_get" (func $environ_get (param i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "clock_time_get" (func $clock_time_get (param i32 i64 i32) (result i32)))
          (import "wasi_snapshot_preview1" "poll_oneoff" (func $poll_oneoff (param i32 i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "random_get" (func $random_get (param i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "proc_exit" (func $proc_exit (param i32)))
          (import "{{AppModule}}" "{{MemoryExport}}" (memory 0))
          (import "{{AppModule}}" "{{Realloc}}" (func $realloc (param i32 i32 i32 i32) (result i32)))
          (import "{{AppModule}}" "{{Initialize}}" (func $initialize))
          (import "{{AppModule}}" "{{Run}}" (func $run (result i32)))
          (global $scratch (mut i32) (i32.const 0))
          (global $next (mut i32) (i32.const 16))
          (global $stdout (mut i32) (i32.const -1))
          (global $stderr (mut i32) (i32.const -1))
          (global $stdin (mut i32) (i32.const -1))
          (global $context (mut i32) (i32.const 0))
          (func (export "{{StartExport}}")
            call $initialize
            call $run
            if
              i32.const 1
              call $proc_exit
            end)
          (func $scratch (result i32)
            global.get $scratch
            i32.eqz
            if
              i32.const 0
              i32.const 0
              i32.const 8
              i32.const 96
              call $realloc
              global.set $scratch
            end
            global.get $scratch)
          (func $alloc_bytes (param i32) (result i32)
            i32.const 0
            i32.const 0
            i32.const 1
            local.get 0
            i32.const 1
            call $max
            call $realloc)
          (func $alloc_words (param i32) (result i32)
            i32.const 0
            i32.const 0
            i32.const 4
            local.get 0
            i32.const 2
            i32.shl
            i32.const 8
            call $max
            call $realloc)
          (func $max (param i32 i32) (result i32)
            local.get 0
            local.get 1
            local.get 0
            local.get 1
            i32.gt_u
            select)
          (func $min (param i32 i32) (result i32)
            local.get 0
            local.get 1
            local.get 0
            local.get 1
            i32.lt_u
            select)
          (func $strlen (param i32) (result i32)
            (local i32)
            block $done
              loop $next
                local.get 0
                local.get 1
                i32.add
                i32.load8_u
                i32.eqz
                br_if $done
                local.get 1
                i32.const 1
                i32.add
                local.set 1
                br $next
              end
            end
            local.get 1)
          ;; A program-owned copy of a string, as the pair (pointer, length) packed in an i64.
          (func $copy_string (param i32 i32) (result i64)
            (local i32)
            local.get 1
            call $alloc_bytes
            local.tee 2
            local.get 0
            local.get 1
            memory.copy
            local.get 2
            i64.extend_i32_u
            local.get 1
            i64.extend_i32_u
            i64.const 32
            i64.shl
            i64.or)
          (func $write_all (param i32 i32 i32) (result i32)
            (local i32)
            call $scratch
            local.set 3
            block $done
              loop $next
                local.get 2
                i32.eqz
                br_if $done
                local.get 3
                local.get 1
                i32.store
                local.get 3
                local.get 2
                i32.store offset=4
                local.get 0
                local.get 3
                i32.const 1
                local.get 3
                i32.const 8
                i32.add
                call $fd_write
                local.get 3
                i32.load offset=8
                i32.eqz
                i32.or
                if
                  i32.const 1
                  return
                end
                local.get 1
                local.get 3
                i32.load offset=8
                i32.add
                local.set 1
                local.get 2
                local.get 3
                i32.load offset=8
                i32.sub
                local.set 2
                br $next
              end
            end
            i32.const 0)

        """;
}
