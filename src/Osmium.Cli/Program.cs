using Osmium.Core.Text;
using System.Diagnostics;
using System.Globalization;
using Osmium.Cli;
using Osmium.Core.Analysis;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(
    System.Runtime.InteropServices.DllImportSearchPath.ApplicationDirectory | System.Runtime.InteropServices.DllImportSearchPath.System32)]
// First of all: system libraries from System32 only, Osmium's own from the program folder.
Osmium.Desktop.NativeLoading.Restrict();
return await Cli.RunAsync(args);

namespace Osmium.Cli
{
    /// <summary>Minimal argument parser: positional args + "--name value" / "--name=value" / "--flag" options. An option
    /// that takes a value never takes the next option as it ("--password --encrypt" has no password): a value that
    /// starts with "--" is given as "--name=--value". After "--" every argument is positional (a file named "-x").
    /// Anything else that starts with '-' ("-psecret") is kept as a stray option, which the command refuses.</summary>
    internal sealed class Args
    {
        public List<string> Positional { get; } = [];
        private readonly Dictionary<string, string?> _opts = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
        {
            "overwrite", "skip", "rename", "no-verify", "explain", "experimental", "verbose", "v", "json", "force",
            "password-stdin", "dedup-chunks", "no-plan-log", "quiet", "q", "all", "allow-remote-encrypted", "no-discovery", "ship-symmetric",
            "encrypt", "help", "h", "hide-sizes", "allow-weak-protection", "allow-slow-kdf",
        };
        private readonly HashSet<string> _withoutValue = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _stray = [];

        public Args(IEnumerable<string> argv)
        {
            var list = argv.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                var a = list[i];
                if (a == "--")
                {
                    Positional.AddRange(list.Skip(i + 1));
                    break;
                }
                if (IsOption(a))
                {
                    string name = a.TrimStart('-');
                    string? value = null;
                    int eq = name.IndexOf('=');
                    if (eq > 0) { value = name[(eq + 1)..]; name = name[..eq]; }
                    else if (!Flags.Contains(name) && i + 1 < list.Count && !IsOption(list[i + 1])) value = list[++i];
                    else if (!Flags.Contains(name)) _withoutValue.Add(name);
                    _opts[name] = value ?? "true";
                }
                else if (a.Length > 1 && a[0] == '-' && !char.IsDigit(a[1])) _stray.Add(a);
                else Positional.Add(a);
            }
        }

        /// <summary>The names of the options given, as typed (without their dashes).</summary>
        public IEnumerable<string> Names => _opts.Keys;

        /// <summary>How a known option is shown in a message: "-q", "--profile".</summary>
        public static string Shown(string name) => name.Length == 1 ? "-" + name : "--" + name;

        /// <summary>The first option that <paramref name="known"/> does not hold, as it is shown: only its dashes and its
        /// first two characters ("--pa…", "-p…"), since what was typed may hold a password ("-psecret",
        /// "--password:secret"); null when every option is known.</summary>
        public string? Unknown(IReadOnlySet<string> known)
        {
            if (_stray.Count > 0) return _stray[0][..2] + "…";
            if (Names.FirstOrDefault(n => !known.Contains(n)) is not { } name) return null;
            string dashes = name.Length == 1 ? "-" : "--";
            return name.Length <= 2 ? dashes + name : dashes + name[..2] + "…";
        }

        /// <summary>The first option, by name, that <paramref name="known"/> does not hold, or null.</summary>
        public string? FirstOutside(IReadOnlySet<string> known) => Names.FirstOrDefault(n => !known.Contains(n));

        private static bool IsOption(string a) => a.StartsWith("--", StringComparison.Ordinal) || (a.StartsWith('-') && a.Length == 2 && !char.IsAsciiDigit(a[1]));

        /// <summary>The options the running command declares (its row of <see cref="Cli.CommandOptions"/>); null before
        /// the command starts.</summary>
        internal IReadOnlySet<string>? Declared { get; set; }

        /// <summary>For tests: called with each option the running command's code reads but does not declare, so a test
        /// run of every command keeps the option tables what the code reads (an option read but not declared would be
        /// refused before the code could read it).</summary>
        internal static Action<string>? UndeclaredRead { get; set; }

        private string Read(string n)
        {
            if (Declared is { } declared && !declared.Contains(n)) UndeclaredRead?.Invoke(n);
            return n;
        }

        public bool Has(string n) => _opts.ContainsKey(Read(n));
        /// <summary>An option that takes a value has none: nothing, or another option, follows it.</summary>
        public bool MissingValue(string n) => _withoutValue.Contains(Read(n));
        /// <summary>The first option that takes a value but was given none.</summary>
        public string? FirstMissingValue => _withoutValue.FirstOrDefault();
        /// <summary>The password of this run, once read (standard input can be read only once).</summary>
        internal string? CachedPassword { get; set; }
        internal bool PasswordRead { get; set; }
        public string? Get(string n) => _opts.GetValueOrDefault(Read(n));
        public string Get(string n, string d) => _opts.GetValueOrDefault(Read(n)) ?? d;
        /// <summary>A size such as 8G, 512M or 4096; one out of range for a number is an error that names the option.</summary>
        public long Size(string n, long d)
        {
            if (!Has(n)) return d;
            string text = Get(n)!;
            try { return ParamValues.ParseNumber(text); }
            catch (ValueOutOfRangeException)
            {
                string why = text.TrimStart().StartsWith('-') ? "out of range" : "too large";
                throw new ArgumentException($"--{n} is {why}: give a size such as 8G or 512M.");
            }
        }

        /// <summary>A whole number; anything else, or one too large, is an error that names the option.</summary>
        public int Int(string n, int d)
        {
            if (!Has(n)) return d;
            return int.TryParse(Get(n), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v
                : throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"--{n} must be a whole number (at most {int.MaxValue:N0})."));
        }
    }

    internal static partial class Cli
    {
        public static async Task<int> RunAsync(string[] argv)
        {
            if (argv.Length == 0 || argv[0] is "-h" or "--help" or "help") { Usage(); return 0; }
            var cmd = argv[0].ToLowerInvariant();
            var a = new Args(argv.Skip(1));
            if (a.Has("help") || a.Has("h")) { Usage(); return 0; }
            if (CommandOptions.TryGetValue(cmd, out var known) && a.Unknown(known) is { } unknown)
                return Fail($"Unknown option '{unknown}' for osmium {cmd}. Run 'osmium help' for the options.");
            if (a.FirstMissingValue is { } missing)
                return Fail(missing.Equals("password", StringComparison.OrdinalIgnoreCase)
                    ? PasswordNeedsAValue
                    : $"--{missing} needs a value: --{missing} <value>, or --{missing}=<value> for a value that starts with --.");
            a.Declared = known;
            if (TooManyArguments(cmd, a.Positional.Count) is { } tooMany) return Fail(tooMany);
            if (OutOfRange(a) is { } outOfRange) return Fail(outOfRange);
            // The password options are checked once, before anything is read: never after an archive was half read.
            if (known?.Contains("password") == true && a.Has("password") && a.Has("password-stdin")) return Fail(PasswordTwice);
            if (EncodersFrom(a) is { } refusedEncoders) return Fail(refusedEncoders);
            using var cts = new CancellationTokenSource();
            // Removed when the run ends (finally below): a run in a process that goes on, as in the tests, leaves none behind.
            void OnCancelKey(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; cts.Cancel(); Console.Error.WriteLine("\nCancelling…"); }
            Console.CancelKeyPress += OnCancelKey;
            // A terminal that closes (SIGHUP) and a request to stop (SIGTERM) cancel like Ctrl+C: nothing half written stays
            // looking complete.
            using var hangUp = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, Cancel);
            using var terminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, Cancel);
            void Cancel(System.Runtime.InteropServices.PosixSignalContext c) { c.Cancel = true; cts.Cancel(); }
            try
            {
                BeforeCommand?.Invoke();
                return cmd switch
                {
                    "a" or "add" or "compress" => await Compress(a, cts.Token),
                    "x" or "extract" => Foreign(a) ? ExtractForeign(a, a.Positional[0], cts.Token) : Extract(a, cts.Token),
                    "l" or "list" => Foreign(a) ? ListForeign(a, a.Positional[0], cts.Token) : List(a),
                    "t" or "test" => Foreign(a) ? TestForeign(a, a.Positional[0], cts.Token) : Test(a, cts.Token),
                    "salvage" => SalvageCmd(a, cts.Token),
                    "i" or "info" => Foreign(a) ? InfoForeign(a, a.Positional[0], cts.Token) : Info(a),
                    "explain" => Explain(a),
                    "analyze" => Analyze(a),
                    "lab" or "bench" => await Lab(a, cts.Token),
                    "tune" => await Tune(a, cts.Token),
                    "methods" => Methods(),
                    "profiles" => Profiles(),
                    "rules" => RulesCmd(a),
                    "worker" => await WorkerCommand.RunAsync(a, cts.Token),
                    "keygen" => WorkerCommand.KeyGen(),
                    "version" or "--version" => Version(),
                    "license" or "licence" or "--license" => License(),
                    _ => Fail($"Unknown command '{cmd}'. Run 'osmium help'."),
                };
            }
            catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
            catch (PasswordRequiredException e) { return Fail(e.Message + " Use --password or --password-stdin."); }
            catch (WrongPasswordException e) { return Fail(e.Message); }
            catch (Osmium.Core.Archives.ExpansionLimitException e) { return Fail(e.Message + " Use --force to extract it anyway."); }
            // The questions an archive's key derivation raises, before its password is asked for: each names the option
            // that answers it (never for a refusal that no option lifts).
            catch (Osmium.Core.Crypto.KdfMemoryLimitException e) { return Fail(MemoryLimitMessage(e)); }
            catch (Osmium.Core.Crypto.KdfCostException e) { return Fail(e.Message + " Run again with --allow-slow-kdf to allow it."); }
            catch (Osmium.Core.Crypto.WeakProtectionException e)
            {
                return Fail(cmd is "a" or "add" or "compress" ? e.Message : e.Message + " Run again with --allow-weak-protection to open it anyway.");
            }
            catch (Osmium.Core.Crypto.UnprotectedDataException e) { return Fail(e.Message + " Run again with --allow-weak-protection to open it anyway."); }
            catch (NotSupportedException e) { return Fail(e); }
            catch (AggregateException e) when (e.Flatten().InnerExceptions.All(i => i is IOException or InvalidDataException or ArgumentException or FormatException or InvalidOperationException or UnauthorizedAccessException))
            {
                return Fail(e.Flatten().InnerExceptions[0]);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or FormatException or InvalidOperationException or UnauthorizedAccessException)
            {
                return Fail(e);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Anything else is a defect in Osmium: one line, and the details only when asked for.
                return Fail(Environment.GetEnvironmentVariable("OSMIUM_DEBUG") == "1"
                    ? "Osmium stopped on an internal error: " + e
                    : "Osmium stopped on an internal error. Run again with OSMIUM_DEBUG=1 for the details, and please report it.");
            }
            finally { Console.CancelKeyPress -= OnCancelKey; }
        }

        /// <summary>Tests only: runs before the command.</summary>
        internal static Action? BeforeCommand { get; set; }

        private static int Fail(string msg) { Console.Error.WriteLine("error: " + msg); return 1; }

        /// <summary>The most arguments each command with a fixed number takes, and how its message says what it takes.</summary>
        private static readonly Dictionary<string, (int Max, string Takes)> Arity = AliasesOf<(int, string)>(new()
        {
            [["x", "extract"]] = (2, "an archive and an optional destination"),
            [["l", "list"]] = (1, "one archive"),
            [["t", "test"]] = (1, "one archive"),
            [["i", "info"]] = (1, "one archive"),
            [["explain"]] = (1, "one archive"),
            [["salvage"]] = (2, "an archive and a destination"),
            [["lab", "bench"]] = (1, "one file"),
            [["tune"]] = (1, "one file"),
            [["rules"]] = (2, "'check' and one rules file"),
            [["methods"]] = (0, "no arguments"),
            [["profiles"]] = (0, "no arguments"),
            [["worker"]] = (0, "no arguments"),
            [["keygen"]] = (0, "no arguments"),
            [["version", "--version"]] = (0, "no arguments"),
            [["license", "licence", "--license"]] = (0, "no arguments"),
        });

        private static Dictionary<string, T> AliasesOf<T>(Dictionary<string[], T> byNames)
        {
            var map = new Dictionary<string, T>(StringComparer.Ordinal);
            foreach (var (names, value) in byNames)
                foreach (var n in names) map[n] = value;
            return map;
        }

        /// <summary>
        /// The numbers a command takes, checked before anything is scanned, read or written: --threads 1 to 1,024,
        /// --mem at least 1 MiB, --block 64 KiB to 2 GiB, --decode-speed 0 to 2. A number outside says "value out of
        /// range" (none is silently taken as another value).
        /// </summary>
        internal static string? OutOfRange(Args a)
        {
            string? Check(string name, long value, long min, long max, string range) =>
                value < min || value > max ? $"--{name} {a.Get(name)}: value out of range ({range})." : null;
            var declared = a.Declared;
            bool Given(string n) => declared?.Contains(n) == true && a.Has(n);
            try
            {
                return Ranges();
            }
            catch (ArgumentException e) { return e.Message; }   // not a number at all

            string? Ranges() => (Given("threads") ? Check("threads", a.Int("threads", 1), 1, 1024, "1 to 1,024") : null)
                ?? (Given("mem") ? Check("mem", a.Size("mem", 1L << 20), 1L << 20, long.MaxValue, "at least 1M") : null)
                ?? (Given("block") ? Check("block", a.Size("block", 1L << 20), 64L << 10, 2L << 30, "64K to 2G") : null)
                ?? (Given("decode-speed") ? Check("decode-speed", a.Int("decode-speed", 0), 0, 2, "0 to 2") : null);
        }

        /// <summary>"osmium t takes one archive; 3 were given": a command never ignores an argument (a script that
        /// tests two archives must not be told both are fine). Checked before anything is read or written.</summary>
        internal static string? TooManyArguments(string cmd, int given) =>
            Arity.TryGetValue(cmd, out var arity) && given > arity.Max
                ? $"osmium {cmd} takes {arity.Takes}; {given} {(given == 1 ? "was" : "were")} given."
                : null;

        /// <summary>
        /// --encoders auto|native|managed, for the commands that compress: chooses the encoders before anything uses
        /// them (auto: the native ones when they load; native: required; managed: the built-in ones, and the native
        /// library is never loaded). Returns a refusal, or null.
        /// </summary>
        internal static string? EncodersFrom(Args a)
        {
            if (a.Declared?.Contains("encoders") != true || a.Get("encoders") is not { } value) return null;
            if (!Osmium.Core.Codecs.Native.NativeEncoders.TryParse(value, out var mode))
                return $"--encoders must be auto, native or managed (got {Osmium.Core.Text.DisplayText.Escape(value)}).";
            ConfigureEncoders(mode,
                mode == Osmium.Core.Codecs.Native.EncoderMode.Managed ? "the built-in encoders were chosen with --encoders managed" : null);
            return null;
        }

        /// <summary>What --encoders calls (tests replace it: the choice holds for the whole process).</summary>
        internal static Action<Osmium.Core.Codecs.Native.EncoderMode, string?> ConfigureEncoders { get; set; } =
            Osmium.Core.Codecs.Native.NativeEncoders.Configure;

        /// <summary>The memory refusal, with the --mem that lifts it when one can: not when the system lacks the free
        /// memory, nor when the PC has less memory than it needs.</summary>
        internal static string MemoryLimitMessage(Osmium.Core.Crypto.KdfMemoryLimitException e)
        {
            long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (e.NotEnoughFreeMemory || e.MoreThanThisPcHas || (total > 0 && e.NeededBytes > total)) return e.Message;
            string mem = e.NeededBytes >= 1L << 30 ? $"{(e.NeededBytes + (1L << 30) - 1) >> 30}G" : $"{(e.NeededBytes + (1L << 20) - 1) >> 20}M";
            return $"{e.Message} Run again with --mem {mem} to allow it.";
        }

        private static HashSet<string> Options(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

        private static readonly string[] PasswordOptions = ["password", "password-stdin"];
        private static readonly string[] PlanOptionNames = ["rules", "dedup", "dedup-chunks", "threads", "mem", "block", "decode-speed", "experimental", "pipeline"];
        /// <summary>What a command that opens an encrypted .osa archive takes about its key derivation: the memory limit
        /// and the two answers to the questions an archive can raise before its password is asked for.</summary>
        private static readonly string[] ReaderProtectionOptions = ["mem", "allow-weak-protection", "allow-slow-kdf"];

        /// <summary>The options each command reads; any other is refused, so a mistyped one ("--pasword", "-p") is
        /// never silently ignored.</summary>
        internal static readonly Dictionary<string, HashSet<string>> CommandOptions = Aliases(new()
        {
            [["a", "add", "compress"]] = Options([.. PasswordOptions, .. PlanOptionNames, "profile", "exclude", "encrypt", "protection", "kdf-iterations",
                "hide-sizes", "workers", "cluster-key", "allow-remote-encrypted", "ship-symmetric", "no-verify", "overwrite", "explain", "no-plan-log",
                "quiet", "q", "spare-copies", "encoders", "force"]),
            [["x", "extract"]] = Options([.. PasswordOptions, .. ReaderProtectionOptions, "overwrite", "skip", "rename", "include", "force", "quiet", "q"]),
            [["l", "list"]] = Options([.. PasswordOptions, .. ReaderProtectionOptions, "force", "v", "verbose"]),
            [["t", "test"]] = Options([.. PasswordOptions, .. ReaderProtectionOptions, "include", "force", "quiet", "q"]),
            [["salvage"]] = Options([.. PasswordOptions, .. ReaderProtectionOptions, "overwrite", "skip", "rename", "force", "quiet", "q"]),
            [["i", "info"]] = Options([.. PasswordOptions, .. ReaderProtectionOptions, "force"]),
            [["explain"]] = Options([.. PasswordOptions, .. ReaderProtectionOptions]),
            [["analyze"]] = Options(),
            [["lab", "bench"]] = Options("profile", "sample", "candidates", "encoders"),
            // tune measures one file with the built-in rules and without chunk deduplication: no --rules or --dedup.
            [["tune"]] = Options([.. PlanOptionNames.Except(["rules", "dedup", "dedup-chunks"]), "profile", "export-rule", "encoders"]),
            [["methods"]] = Options(),
            [["profiles"]] = Options(),
            [["rules"]] = Options(),
            [["worker"]] = Options("key", "port", "bind", "slots", "mem", "name", "no-discovery", "encoders"),
            [["keygen"]] = Options(),
            [["version", "--version"]] = Options(),
            [["license", "licence", "--license"]] = Options(),
        });

        private static Dictionary<string, HashSet<string>> Aliases(Dictionary<string[], HashSet<string>> byNames)
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var (names, options) in byNames)
                foreach (var n in names) map[n] = options;
            return map;
        }

        /// <summary>The archive named first is in a format other than .osa (the .osa code path is unchanged).</summary>
        private static bool Foreign(Args a) => a.Positional.Count > 0 && ForeignKind(a.Positional[0]) is not null;

        // An error message may quote an archive (a name, a stored text): it is shown escaped.
        private static int Fail(Exception e) =>
            Fail(Environment.GetEnvironmentVariable("OSMIUM_DEBUG") == "1" ? e.ToString() : Osmium.Core.Text.DisplayText.Message(e.Message));

        private static void Usage() => Console.WriteLine("""
            Osmium — maximum-ratio archiver

            Usage: osmium <command> [options]

              a <archive.osa> <files/dirs…>   Compress
                  --profile store|fast|balanced|max|ultra|insane|exhaustive   (default balanced)
                  --pipeline "x86+lzma(dict=64M,lc=0,lp=2,pb=2)"   force one pipeline for every file
                  --rules rules.json   per-file rules / patches      --exclude "*.tmp,build/**"
                  --dedup off|files|chunks   --block 256M   --threads N   --mem 8G
                  --decode-speed 0|1|2  (penalise slow-to-decode codecs)   --experimental
                  --password-stdin | --password <pw>   --encrypt (ask for the password)
                  --protection standard|strong|maximum|compatible   how much work every password guess costs (default
                                 standard: Argon2id with 1 GiB of memory; compatible: PBKDF2, which Osmium 0.1 can open)
                  --kdf-iterations N   PBKDF2 iterations, with --protection compatible only (default 600000)
                  --hide-sizes   pad encrypted blocks so their exact sizes are hidden (Osmium 0.1 cannot open such archives)
                  --workers host:port,…  --cluster-key OSM1-…   (distribute work)
                  --no-verify   --overwrite   --explain   --no-plan-log
                  --spare-copies auto|always|never   a spare copy of the file list and header at the end (default auto:
                                 for archives of 1 MiB and more whose file list is small next to their data)
                  --encoders auto|native|managed   LZMA and Zstandard encoders: native when they load (auto, the default),
                                 required (native), or Osmium's built-in ones (managed); also for lab, tune and worker
              a <archive.zip> <files/dirs…>   Write a ZIP file (not encrypted)   --exclude "…"   --no-verify   --overwrite
                  --force   with --overwrite: replace the old ZIP file even when files were left out of the new one
              x <archive> [dest]     Extract   (--overwrite | --skip | --rename, --include glob, --force)
              l <archive> [-v]       List contents        t <archive>    Test (full decode + checksums)
              info <archive>         Archive details      explain <archive>  Show planner decisions
              salvage <archive> <dest>   Recover every file that verifies from a damaged archive; list what was lost
                  --password-stdin | --password <pw>   --overwrite | --skip | --rename   --force
              analyze <files…>       Detect type / class / statistics
              lab <file> [--profile p] [--sample 4M] [--candidates "spec;spec"]   Benchmark candidates
              tune <file> [--profile insane] [--export-rule rules.json]   Search the best pipeline for a file
              methods | profiles     List codecs/filters with parameters, or profiles
              rules check <rules.json>
              worker --key OSM1-… [--port 46510] [--bind IP] [--slots N] [--mem 4G]   Lend this machine to a cluster
              keygen                 Create a cluster pairing key
              license                Show the license and third-party notices
              version                Show the version

            x, l, t and info read .osa archives, ZIP (also AES-encrypted ZIP), 7z, TAR (also .tar.gz, .tgz, .tar.bz2,
            .tar.xz and .tar.zst) and single .gz, .bz2, .xz and .zst files (extracted next to themselves), recognised
            by their content. Passwords: --password-stdin | --password <pw> (--password=<pw> when it starts with --).
            Encrypted .osa archives (x, l, t, info, salvage, explain): --mem 4G sets the memory that checking the password
            may use; --allow-weak-protection opens one protected more weakly than any Osmium preset, or holding data
            outside its protected parts; --allow-slow-kdf one whose password check takes more work than any preset.
            Options a command does not know are refused; "--" ends the options, for a file whose name starts with '-'.
            --force extracts an archive that expands to more than 1,000 times its size; names that would leave the
            destination, links and devices are never extracted.

            Exit codes: 0 done; 1 error; 2 files damaged, failed or left out; 3 (t) every file verified, with
            warnings (such as a damaged spare copy of the file list); 4 (t) none damaged, but some could not be
            checked within the memory limit (--mem); 130 cancelled.

            Osmium is licensed under MITNC-1.0 (MIT terms for everyone except Anthropic, PBC and its affiliates)
            and comes with no warranty.
            Keep backups, and test archives (osmium t) before deleting originals.
            """);

        private static int Version()
        {
            Console.WriteLine("osmium " + (typeof(Cli).Assembly.GetName().Version?.ToString(3) ?? "?"));
            Console.WriteLine("Encoders: " + Osmium.Core.Codecs.Native.NativeEncoders.Describe());
            Console.WriteLine("MITNC-1.0 (MIT terms for everyone except Anthropic, PBC and its affiliates), provided as is without warranty.");
            Console.WriteLine("Run 'osmium license' for the license and third-party notices.");
            return 0;
        }

        private static int License()
        {
            foreach (var (name, title) in new[] { ("Osmium.LICENSE.txt", "Osmium license"), ("Osmium.THIRD-PARTY-NOTICES.txt", "Third-party notices") })
            {
                using var stream = typeof(Cli).Assembly.GetManifestResourceStream(name);
                if (stream is null) return Fail($"The {title.ToLowerInvariant()} are missing from this build; see https://github.com/windfastt/osmium.");
                using var reader = new StreamReader(stream);
                Console.WriteLine(reader.ReadToEnd().TrimEnd());
                Console.WriteLine();
            }
            return 0;
        }

        // ------------------------------------------------------------ compress

        /// <summary>Standard input as bytes, for tests (the console's own stream otherwise).</summary>
        internal static Func<Stream>? StandardInputOverride { get; set; }

        /// <summary>
        /// The password given with --password-stdin or --password, read once per run; null when neither was given.
        /// A --password without a value and an empty password are refused (an empty password would write an archive
        /// without encryption). Standard input is read as UTF-8, one line, with one trailing CR/LF and a leading byte
        /// order mark removed.
        /// </summary>
        private const string PasswordNeedsAValue =
            "--password needs a value: --password-stdin reads it from standard input, or give --password <password> (--password=<password> for one that starts with --).";

        private const string PasswordTwice = "Give the password once: with --password-stdin or with --password, not both.";

        /// <param name="reading">For opening an archive: an empty password is then a password like any other (an
        /// archive made elsewhere may have one); it never protects a new archive.</param>
        internal static string? Password(Args a, bool reading = false)
        {
            if (a.PasswordRead) return a.CachedPassword;
            string? pw;
            if (a.Has("password-stdin") && a.Has("password")) throw new ArgumentException(PasswordTwice);
            if (a.Has("password-stdin")) pw = ReadPasswordLine();
            else if (a.Has("password"))
            {
                if (a.MissingValue("password")) throw new ArgumentException(PasswordNeedsAValue);
                pw = a.Get("password");
                Console.Error.WriteLine("warning: a password given with --password can be seen by other programs on this computer; --password-stdin keeps it private.");
            }
            else return null;
            if (string.IsNullOrEmpty(pw) && !reading) throw new ArgumentException("An empty password cannot protect an archive.");
            pw ??= "";
            a.CachedPassword = pw;
            a.PasswordRead = true;
            return pw;
        }

        /// <summary>One line of standard input as UTF-8 (not the console's code page), without its CR/LF and without a
        /// leading byte order mark.</summary>
        private static string ReadPasswordLine()
        {
            var stdin = StandardInputOverride?.Invoke() ?? Console.OpenStandardInput();
            var bytes = new List<byte>();
            while (true)
            {
                int b = stdin.ReadByte();
                if (b < 0 || b == '\n') break;
                bytes.Add((byte)b);
                if (bytes.Count > 1 << 16) throw new ArgumentException("The password on standard input is too long.");
            }
            if (bytes.Count > 0 && bytes[^1] == '\r') bytes.RemoveAt(bytes.Count - 1);
            // A byte order mark (a password file saved as "UTF-8 with BOM") marks the file, not the password.
            if (bytes.Count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes.RemoveRange(0, 3);
            try { return new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.ToArray()); }
            catch (System.Text.DecoderFallbackException) { throw new ArgumentException("The password on standard input is not UTF-8 text."); }
        }

        /// <param name="tuning">For tune: the built-in rules only, and no chunk deduplication (it measures one file).</param>
        internal static PlanOptions PlanOptionsFrom(Args a, Profile profile, Action<string> log, Action<string, double>? progress = null, bool tuning = false)
        {
            var rules = RuleSet.BuiltIn();
            if (!tuning && a.Get("rules") is { } rf)
            {
                rules = RuleSet.Combine(rules, RuleSet.Load(rf, RuleSet.LayerJob).WithoutInvalid(MethodRegistry.Default, out var leftOut));
                foreach (var problem in leftOut) Console.Error.WriteLine($"rules: {problem}");
            }
            var dedup = tuning ? DedupMode.Off : a.Get("dedup")?.ToLowerInvariant() switch
            {
                "off" => DedupMode.Off, "files" => DedupMode.Files, "chunks" => DedupMode.Chunks, null => (DedupMode?)null,
                var v => throw new ArgumentException($"--dedup must be off, files or chunks (got {v})"),
            };
            return new PlanOptions
            {
                Profile = profile,
                Rules = rules,
                Threads = a.Int("threads", Environment.ProcessorCount),
                MemoryBudget = a.Size("mem", MemoryBudgets.Default()),
                Dedup = !tuning && a.Has("dedup-chunks") ? DedupMode.Chunks : dedup,
                BlockCap = a.Has("block") ? a.Size("block", 0) : null,
                DecodeSpeedWeight = a.Int("decode-speed", 0),
                AllowExperimental = a.Has("experimental") || profile.Experimental,
                ForcedPipeline = a.Get("pipeline"),
                Log = log,
                Progress = progress,
            };
        }

        internal const string KdfIterationsNeedCompatible =
            "--kdf-iterations sets PBKDF2 and applies only to --protection compatible. New archives use Argon2id.";

        /// <summary>
        /// The key derivation of a new encrypted archive: <c>--protection standard|strong|maximum|compatible</c> (default
        /// standard); <c>--kdf-iterations</c> only with compatible (600,000 by default), within the range the settings
        /// allow.
        /// </summary>
        internal static Osmium.Core.Crypto.KdfParameters ProtectionFrom(Args a)
        {
            string protection = a.Get("protection")?.ToLowerInvariant() ?? "standard";
            if (protection != "compatible" && a.Has("kdf-iterations")) throw new ArgumentException(KdfIterationsNeedCompatible);
            return protection switch
            {
                "standard" => Osmium.Core.Crypto.KdfPresets.Standard,
                "strong" => Osmium.Core.Crypto.KdfPresets.Strong,
                "maximum" => Osmium.Core.Crypto.KdfPresets.Maximum,
                "compatible" => Osmium.Core.Crypto.KdfPresets.Compatible(a.Int("kdf-iterations", Osmium.Core.Crypto.KdfPresets.CompatibleIterations)),
                _ => throw new ArgumentException($"--protection must be standard, strong, maximum or compatible (got {a.Get("protection")})."),
            };
        }

        private static async Task<int> Compress(Args a, CancellationToken ct)
        {
            if (a.Positional.Count < 2) return Fail("usage: osmium a <archive.osa> <inputs…>");
            string output = a.Positional[0];
            switch (ArchiveTypeOf(output, out var refusal))
            {
                case "zip": return await CompressZip(a, output, ct);
                case "refused": return Fail(refusal!);
            }
            if (a.Has("force")) return Fail("--force applies to ZIP files (replace the old one even when files were left out).");
            if (!output.EndsWith(Osa.Extension, StringComparison.OrdinalIgnoreCase)) output += Osa.Extension;
            var spareCopies = a.Get("spare-copies")?.ToLowerInvariant() switch
            {
                null or "auto" => SpareCopyPolicy.Auto,
                "always" => SpareCopyPolicy.Always,
                "never" => SpareCopyPolicy.Never,
                var v => throw new ArgumentException($"--spare-copies must be auto, always or never (got {v})."),
            };
            // The protection and the password first: a refused one must stop the run before anything is planned or written.
            var kdf = ProtectionFrom(a);
            bool padBlocks = a.Has("hide-sizes");
            if (padBlocks && kdf.Algorithm != Osmium.Core.Crypto.KdfAlgorithm.Argon2id)
                return Fail("--hide-sizes needs Argon2id protection: it cannot be used with --protection compatible.");
            string? password = Password(a);
            if (password is null && a.Has("encrypt"))
            {
                if (Console.IsInputRedirected) return Fail("--encrypt needs a password: give it with --password-stdin.");
                password = PromptPassword("Password: ");
                if (string.IsNullOrEmpty(password)) return Fail("An empty password cannot protect an archive.");
                if (PromptPassword("Repeat the password: ") != password) return Fail("The passwords do not match; nothing was written.");
            }
            if (password is null && (padBlocks || a.Has("protection") || a.Has("kdf-iterations")))
                return Fail($"{(padBlocks ? "--hide-sizes" : a.Has("protection") ? "--protection" : "--kdf-iterations")} applies to encrypted archives: "
                    + "give a password with --password-stdin, or --encrypt to be asked.");
            if (password is not null)
            {
                ArchiveBuilder.CheckProtection(new BuildOptions
                {
                    OutputPath = output, Password = password, Kdf = kdf, PadBlocks = padBlocks, MemoryBudget = a.Size("mem", MemoryBudgets.Default()),
                });
                if (password.Length < 12)
                    Console.Error.WriteLine("warning: this password is short or easy to guess. A long, unique passphrase is what keeps the archive safe: use four or more random words.");
                if (kdf.Algorithm == Osmium.Core.Crypto.KdfAlgorithm.Pbkdf2Sha512)
                    Console.Error.WriteLine("note: compatible protection (PBKDF2) lets Osmium 0.1 open this archive, but guessing the password costs far less than with Argon2id.");
            }
            var profile = Profile.ByName(a.Get("profile", "balanced"));
            if (profile.Experimental && !a.Has("experimental"))
                Console.Error.WriteLine($"note: profile '{profile.Name}' is experimental.");
            bool quiet = a.Has("quiet") || a.Has("q");
            var sw = Stopwatch.StartNew();
            var progress = new ProgressLine(quiet);

            var scan = Scanner.Scan(a.Positional.Skip(1), new ScanOptions
            {
                Excludes = (a.Get("exclude") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            }, ct);
            if (scan.Files.Count == 0 && scan.Dirs.Count == 0) return Fail("nothing to compress");
            var log = new List<string>();
            var po = PlanOptionsFrom(a, profile, log.Add, (phase, f) => progress.Update($"{phase} {f:P0}"));

            await using var cluster = await ClusterSetup.CreateAsync(a, po, encrypted: password is not null, ct);
            if (cluster is not null) po = po with { Trials = cluster.Trials, Threads = po.Threads };

            var plan = await new Planner(po).BuildAsync(scan, ct);
            progress.Done();
            if (!quiet)
                Console.WriteLine($"Planned {plan.Files.Count:N0} files ({Fmt.Bytes(plan.TotalInput)}) into {plan.Groups.Count} group(s), {plan.Blocks.Count} block(s) — profile {profile.Name}");
            if (a.Has("explain"))
                foreach (var line in plan.Groups.SelectMany(g => g.Explain)) Console.WriteLine("  " + line);

            var result = await ArchiveBuilder.BuildAsync(plan, new BuildOptions
            {
                OutputPath = output,
                Password = password,
                Kdf = kdf,
                PadBlocks = padBlocks,
                VerifyBlocks = !a.Has("no-verify"),
                Overwrite = a.Has("overwrite"),
                Threads = po.Threads + (cluster?.ExtraSlots ?? 0),
                MemoryBudget = po.MemoryBudget,
                StorePlanLog = !a.Has("no-plan-log"),
                SpareCopies = spareCopies,
                Compressor = cluster?.Compressor ?? LocalBlockCompressor.Instance,
                Progress = p => progress.Update($"{p.Phase} {Fmt.Pct(p.BytesIn, p.BytesInTotal)}  {Fmt.Bytes(p.BytesIn)} → {Fmt.Bytes(p.BytesOut)}  [{p.BlocksDone}/{p.BlocksTotal}] {p.Detail}"),
            }, ct);
            progress.Done();
            foreach (var w in result.Warnings) Console.Error.WriteLine("warning: " + w);
            if (!quiet)
            {
                Console.WriteLine($"Created {result.Path}");
                Console.WriteLine($"  {Fmt.Bytes(result.InputBytes)} → {Fmt.Bytes(result.OutputBytes)}  ({result.Ratio:P2} of original, {1 - result.Ratio:P2} saved) in {sw.Elapsed.TotalSeconds:F1}s (planning {(sw.Elapsed - result.Elapsed).TotalSeconds:F1}s)");
                Console.WriteLine($"  To extract: ~{Fmt.Duration(result.EstimatedDecodeSeconds)} on one core, up to {Fmt.Bytes(result.MaxDecodeMemory)} RAM per block");
            }
            return 0;
        }

        // ------------------------------------------------------------ extract / test / list

        private static OsaReader Open(Args a, string path)
        {
            var r = OsaReader.Open(path, ReadOptions(a));
            foreach (var w in r.Warnings) Console.Error.WriteLine("warning: " + Msg(w));
            return r;
        }

        /// <summary>
        /// How a command opens an .osa archive: the password from the options or a prompt, asked only after every check
        /// of the archive's key derivation that needs none (<c>--mem</c> is its memory limit; <c>--allow-weak-protection</c>
        /// and <c>--allow-slow-kdf</c> answer the questions an archive can raise), and "Checking the password…" on the
        /// error stream when the check takes longer than half a second.
        /// </summary>
        internal static OsaOpenOptions ReadOptions(Args a) => new()
        {
            Password = () => Password(a, reading: true) ?? PromptPassword(),
            KdfMemoryLimit = a.Size("mem", MemoryBudgets.Default()),
            Protection = a.Has("allow-weak-protection") ? Osmium.Core.Crypto.ProtectionPolicy.AllowWeak : Osmium.Core.Crypto.ProtectionPolicy.Default,
            AllowSlowKdf = a.Has("allow-slow-kdf"),
            KdfProgress = new PasswordCheckNotice(a.Declared?.Contains("quiet") == true && (a.Has("quiet") || a.Has("q"))),
        };

        /// <summary>Says "Checking the password…" once, when the key derivation is still running half a second after
        /// its first progress report.</summary>
        private sealed class PasswordCheckNotice(bool quiet) : IProgress<double>
        {
            private readonly Stopwatch _since = new();
            private bool _shown;

            public void Report(double value)
            {
                if (quiet) return;
                lock (_since)
                {
                    if (_shown) return;
                    if (!_since.IsRunning) _since.Start();
                    else if (_since.Elapsed.TotalSeconds >= 0.5 && value < 1)
                    {
                        _shown = true;
                        Console.Error.WriteLine("Checking the password…");
                    }
                }
            }
        }

        private static string? PromptPassword() => PromptPassword("Password: ");

        private static string? PromptPassword(string label)
        {
            if (Console.IsInputRedirected) return null;
            Console.Error.Write(label);
            var sb = new System.Text.StringBuilder();
            // Read Ctrl+C as a key so it can end the prompt (otherwise ReadKey keeps waiting after the cancel handler).
            bool treatCtrlC = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            try
            {
                while (true)
                {
                    var k = Console.ReadKey(intercept: true);
                    var action = Osmium.Desktop.TextInput.ClassifyPromptKey(k.Key, k.Modifiers, k.KeyChar);
                    if (action == Osmium.Desktop.TextInput.PromptAction.Enter) break;
                    if (action == Osmium.Desktop.TextInput.PromptAction.Cancel)
                    {
                        Console.Error.WriteLine();
                        throw new OperationCanceledException();
                    }
                    if (action == Osmium.Desktop.TextInput.PromptAction.Backspace) { if (sb.Length > 0) sb.Length--; }
                    else if (action == Osmium.Desktop.TextInput.PromptAction.Append) sb.Append(k.KeyChar);
                }
            }
            finally { Console.TreatControlCAsInput = treatCtrlC; }
            Console.Error.WriteLine();
            return sb.ToString();
        }

        private static int Extract(Args a, CancellationToken ct)
        {
            if (a.Positional.Count < 1) return Fail("usage: osmium x <archive> [destination]");
            // The default folder is named as for every other format: "...osa" gives "...osa files", never "..".
            string dest = a.Positional.Count > 1 ? a.Positional[1]
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(a.Positional[0]))!, Osmium.Core.Archives.ArchiveSources.StemOf(a.Positional[0]));
            if (a.Positional.Count == 1 && IsLink(dest)) return Fail(DerivedLink(dest));
            var patterns = IncludePatterns(a);
            Func<ArchiveEntry, bool>? sel = patterns is null ? null : e => patterns.Any(x => Glob.IsMatch(x, e.Path));
            using var r = Open(a, a.Positional[0]);
            if (sel is not null && !r.Entries.Any(e => !e.IsDirectory && sel(e))) return NothingIncluded();
            var mode = a.Has("overwrite") ? OverwriteMode.Overwrite : a.Has("skip") ? OverwriteMode.Skip : OverwriteMode.Rename;
            // The same checks as for every other format, on what is selected: how far it expands, and the free space it
            // needs (a volume that does not say, such as a network share, is not refused for it).
            long selected = r.Entries.Where(e => !e.IsDirectory && (sel?.Invoke(e) ?? true)).Sum(e => e.Size);
            if (!a.Has("force"))
            {
                CheckExpansion(selected, r.FileLength);
                if (FreeSpaceShortfall(dest, selected) is { } shortfall) return Fail(shortfall);
            }
            var progress = new ProgressLine(a.Has("quiet"));
            var sw = Stopwatch.StartNew();
            var res = Extractor.Extract(r, dest, sel, new ExtractOptions { Overwrite = mode, MemoryBudget = a.Size("mem", MemoryBudgets.Default()) },
                new Progress<ExtractProgress>(p => progress.Update($"Extracting {Fmt.Pct(p.BytesDone, p.BytesTotal)}  {p.FilesDone}/{p.FilesTotal} files")), ct);
            progress.Done();
            foreach (var e in res.Errors) Console.Error.WriteLine("error: " + Msg(e));
            foreach (var w in res.Warnings) Console.Error.WriteLine("warning: " + Msg(w));
            int newer = res.FilesNeedingNewerVersion, damaged = res.FilesFailed - newer;
            Console.WriteLine($"Extracted {res.FilesOk} file(s) to {dest} in {sw.Elapsed.TotalSeconds:F1}s{(res.FilesSkipped > 0 ? $", {res.FilesSkipped} skipped" : "")}" +
                              $"{(res.SkippedUnsafe > 0 ? $", {res.SkippedUnsafe} refused (unsafe names)" : "")}" +
                              $"{(damaged > 0 ? $", {damaged} FAILED" : "")}{(newer > 0 ? $", {newer} need a newer version of Osmium" : "")}");
            return res.FilesFailed == 0 && res.Errors.Count == 0 ? 0 : 2;
        }

        /// <summary>
        /// The patterns of --include for x and t, every format: a comma-separated list of globs, each trimmed, empty
        /// ones dropped ("*.txt, *.md" is two patterns). One that is all commas or blanks is an error, not "everything".
        /// </summary>
        internal static List<System.Text.RegularExpressions.Regex>? IncludePatterns(Args a)
        {
            if (a.Get("include") is not { } include) return null;
            var globs = include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (globs.Length == 0) throw new ArgumentException("--include needs at least one pattern, such as --include \"*.txt,docs/**\".");
            // "docs" and "docs/" also select everything under a folder of that name.
            return [.. globs.Select(g => g.TrimEnd('/')).Where(g => g.Length > 0).SelectMany(g => new[] { Glob.ToRegex(g), Glob.ToRegex(g + "/**") })];
        }

        /// <summary>--include that matched no file: a warning, and a run that did not do what it was asked.</summary>
        private static int NothingIncluded()
        {
            Console.Error.WriteLine("warning: --include matched no file in the archive; nothing was done.");
            return 2;
        }

        /// <summary>The import limit on expansion (more than 1,000 times the archive's size, and more than 1 GiB),
        /// applied to what is selected.</summary>
        private static void CheckExpansion(long output, long archiveLength)
        {
            var limits = Osmium.Core.Archives.ImportLimits.Default;
            if (output > limits.ExpansionFloorBytes && output > limits.MaxExpansionRatio * archiveLength)
                throw new Osmium.Core.Archives.ExpansionLimitException(limits.MaxExpansionRatio, output);
        }

        /// <summary>The free space a selection needs at the destination, as for every other format: what stays free
        /// afterwards must be the larger of 1 GiB and 2 % of the drive. Null when it fits, or when the volume does not
        /// say (a network share given by its UNC path, for one).</summary>
        private static string? FreeSpaceShortfall(string destination, long output)
        {
            if (output <= 0) return null;
            long free, size;
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))!);
                if (!drive.IsReady) return null;
                free = drive.AvailableFreeSpace;
                size = drive.TotalSize;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
            var limits = Osmium.Core.Archives.ImportLimits.Default;
            double reserve = Math.Max(limits.FreeSpaceReserveBytes, limits.FreeSpaceReserveFraction * size);
            return (double)free - output >= reserve ? null
                : $"not enough free space: the files need {Fmt.Bytes(output)} and {Fmt.Bytes((long)reserve)} must stay free, but the drive has {Fmt.Bytes(free)} free; re-run with --force to continue.";
        }

        /// <summary>The destination is a link or junction: a derived destination is never followed through one.</summary>
        internal static bool IsLink(string path)
        {
            try { return new DirectoryInfo(path) is { Exists: true, LinkTarget: not null } || new FileInfo(path) is { Exists: true, LinkTarget: not null }; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        internal static string DerivedLink(string dest) =>
            $"{Msg(dest)} is a link: give the destination folder to extract into explicitly.";

        /// <summary>"N file(s) damaged, M file(s) need a newer version of Osmium" for a test or extract that did not verify.</summary>
        private static string FailureSummary(ExtractResult res)
        {
            int newer = res.FilesNeedingNewerVersion, damaged = res.FilesFailed - newer;
            var parts = new List<string>();
            bool onlyNewer = res.OnlyNewerVersionErrors();
            if (damaged > 0 || newer == 0) parts.Add($"{damaged} file(s) damaged");
            if (newer > 0) parts.Add($"{newer} file(s) need a newer version of Osmium{(onlyNewer ? " (the rest verified)" : "")}");
            if (res.FilesNotChecked > 0) parts.Add($"{res.FilesNotChecked} file(s) could not be checked within the memory limit");
            if (!onlyNewer) parts.Add($"{res.Errors.Count} error(s)");
            return string.Join(", ", parts);
        }

        private static int Test(Args a, CancellationToken ct)
        {
            if (a.Positional.Count < 1) return Fail("usage: osmium t <archive>");
            var patterns = IncludePatterns(a);
            Func<ArchiveEntry, bool>? sel = patterns is null ? null : e => patterns.Any(x => Glob.IsMatch(x, e.Path));
            using var r = Open(a, a.Positional[0]);
            if (sel is not null && !r.Entries.Any(e => !e.IsDirectory && sel(e))) return NothingIncluded();
            if (!a.Has("force")) CheckExpansion(r.Entries.Where(e => !e.IsDirectory && (sel?.Invoke(e) ?? true)).Sum(e => e.Size), r.FileLength);
            var progress = new ProgressLine(a.Has("quiet"));
            var res = Extractor.Test(r, sel, new ExtractOptions { MemoryBudget = a.Size("mem", MemoryBudgets.Default()) },
                new Progress<ExtractProgress>(p => progress.Update($"Testing {Fmt.Pct(p.BytesDone, p.BytesTotal)}")), ct);
            progress.Done();
            foreach (var e in res.Errors) Console.Error.WriteLine("error: " + Msg(e));
            foreach (var w in res.Warnings) Console.Error.WriteLine("warning: " + Msg(w));
            bool ok = res.FilesFailed == 0 && res.Errors.Count == 0;
            if (!ok)
            {
                Console.WriteLine($"FAILED — {FailureSummary(res)}.");
                return 2;
            }
            if (res.FilesNotChecked > 0)
            {
                // Not damage: the pieces of these files change block more often than the memory given lets Test keep up with.
                Console.WriteLine($"NOT VERIFIED — {res.FilesNotChecked} file(s) could not be checked within the memory limit (none was found damaged); "
                    + $"{res.FilesOk} file(s) verified. Run again with a larger --mem.");
                return 4;
            }
            if (res.Warnings.Count > 0)
            {
                // Every file verified, but something else is not as it should be (a damaged spare copy of the file
                // list, a header that had to be read from its copy): not a plain OK.
                Console.WriteLine($"OK with {res.Warnings.Count} warning(s) — {res.FilesOk} file(s), {r.Blocks.Count} block(s) verified; see the warnings above.");
                return 3;
            }
            Console.WriteLine($"OK — {res.FilesOk} file(s), {r.Blocks.Count} block(s) verified.");
            return 0;
        }

        private static int SalvageCmd(Args a, CancellationToken ct)
        {
            if (a.Positional.Count < 2) return Fail("usage: osmium salvage <archive> <destination>");
            var progress = new ProgressLine(a.Has("quiet"));
            var res = Salvage.Run(a.Positional[0], a.Positional[1], () => Password(a, reading: true) ?? PromptPassword(), new SalvageOptions
            {
                Overwrite = a.Has("overwrite") ? OverwriteMode.Overwrite : a.Has("skip") ? OverwriteMode.Skip : OverwriteMode.Rename,
                MaxExpansion = a.Has("force") ? double.PositiveInfinity : 200,
                CheckFreeSpace = !a.Has("force"),
                // A password given on the command line says the archive is encrypted, even when nothing left in it does.
                PasswordGiven = a.Has("password") || a.Has("password-stdin"),
                MemoryBudget = a.Size("mem", MemoryBudgets.Default()),
                Protection = a.Has("allow-weak-protection") ? Osmium.Core.Crypto.ProtectionPolicy.AllowWeak : Osmium.Core.Crypto.ProtectionPolicy.Default,
                AllowSlowKdf = a.Has("allow-slow-kdf"),
                Progress = p => progress.Update($"{p.Phase} {Fmt.Pct(p.Done, p.Total)}"),
            }, ct);
            progress.Done();
            if (res.Refused is not null) return Fail(Msg(res.Refused) + "; re-run with --force to continue.");
            foreach (var line in res.Summary()) Console.WriteLine(Msg(line));
            return res.ExitCode; // 0 everything recovered, 2 something was lost
        }

        /// <summary>"yes, password verified (AES-256-GCM; key from …)": what an open reader of an encrypted archive has
        /// checked (the password against the verifier, and the file list by its authentication), or "no".</summary>
        internal static string EncryptedText(OsaReader r) => r.Header.Encryption is not { } e ? "no"
            : $"yes, password verified (AES-256-GCM; key from {e.Kdf.Describe()}"
                + (e.Kdf.Algorithm == Osmium.Core.Crypto.KdfAlgorithm.Pbkdf2Sha512 ? "; Osmium 0.1 can open it" : "")
                + (r.Header.PaddedBlocks ? "; exact sizes hidden" : "") + ")";

        private static int List(Args a)
        {
            if (a.Positional.Count < 1) return Fail("usage: osmium l <archive>");
            using var r = Open(a, a.Positional[0]);
            if (r.Header.Encrypted) Console.WriteLine($"Encrypted:    {EncryptedText(r)}");
            bool v = a.Has("v") || a.Has("verbose");
            foreach (var e in r.Entries)
            {
                if (e.IsDirectory) { if (v) Console.WriteLine($"{"<dir>",14}  {DateText.Local(e.ModifiedUtc)}  {Esc(e.Path)}/"); continue; }
                string method = v && e.Segments.Count > 0 ? "  " + Esc(r.Blocks[e.Segments[0].Frame].Descriptor.Spec.ToString()) : "";
                Console.WriteLine($"{e.Size,14:N0}  {DateText.Local(e.ModifiedUtc)}  {Esc(e.Path)}{method}");
            }
            Console.WriteLine($"{r.TotalUnpacked,14:N0}  {r.Entries.Count(e => !e.IsDirectory)} file(s) in {Fmt.Bytes(r.FileLength)} ({(double)r.FileLength / Math.Max(1, r.TotalUnpacked):P2})");
            return 0;
        }

        private static int Info(Args a)
        {
            if (a.Positional.Count < 1) return Fail("usage: osmium info <archive>");
            // Without a password (none given, and no console to ask on), only what the header claims: that is not yet
            // "encrypted", which only the password check and the file list's authentication can say.
            if (!a.Has("password") && !a.Has("password-stdin") && Console.IsInputRedirected
                && OsaReader.Peek(a.Positional[0]) is { ClaimsEncryption: true } peek)
            {
                Console.WriteLine($"Archive:      {Path.GetFullPath(a.Positional[0])}");
                Console.WriteLine($"Encrypted:    {peek.ProtectionText["Encrypted: ".Length..]}");
                Console.WriteLine("              Give the password (--password-stdin) to see what the archive holds.");
                return 0;
            }
            using var r = Open(a, a.Positional[0]);
            Console.WriteLine($"Archive:      {r.Path}");
            Console.WriteLine($"Format:       .osa {Osa.Major}.{r.Header.Minor}   created by {Osmium.Core.Text.DisplayText.Escape(r.Creator ?? "?", Osmium.Core.Text.DisplayText.MetadataMax)}");
            Console.WriteLine($"Spare copy:   {SpareCopyText(r.SpareCopyStatus)}");
            Console.WriteLine($"Encrypted:    {EncryptedText(r)}");
            Console.WriteLine($"Experimental: {(r.Header.Experimental ? "yes" : "no")}");
            Console.WriteLine($"Profile:      {Osmium.Core.Text.DisplayText.Escape(r.Index.MetaString("profile") ?? "?", Osmium.Core.Text.DisplayText.MetadataMax)}");
            Console.WriteLine($"Content:      {r.Entries.Count(e => !e.IsDirectory):N0} files, {r.Entries.Count(e => e.IsDirectory):N0} dirs, {Fmt.Bytes(r.TotalUnpacked)}");
            Console.WriteLine($"Archive size: {Fmt.Bytes(r.FileLength)} ({(double)r.FileLength / Math.Max(1, r.TotalUnpacked):P2})");
            Console.WriteLine($"Dedup:        {Fmt.Bytes(r.TotalUnpacked - r.TotalStoredRaw)} saved by deduplication");
            Console.WriteLine($"Extract cost: ~{Fmt.Duration(r.EstimatedDecodeSeconds)} single-core, ≤ {Fmt.Bytes(r.MaxBlockDecodeMemory)} RAM per block");
            Console.WriteLine($"Blocks ({r.Blocks.Count}):");
            foreach (var b in r.Blocks)
                Console.WriteLine($"  #{b.Frame,-4} {Fmt.Bytes(b.RawSize),10} → {Fmt.Bytes(b.PackedSize),10}  {Esc(b.Descriptor.Spec.ToString())}");
            if (r.NewerVersion is { } newer)
                Console.WriteLine($"Note: {Msg(newer.Message)} Blocks marked \"needs a newer Osmium\" cannot be extracted by this version; the others can.");
            return 0;
        }

        private static string SpareCopyText(SpareCopyStatus status) => status switch
        {
            SpareCopyStatus.Present => "yes, of the file list and header",
            SpareCopyStatus.Damaged => "damaged (run osmium t for details)",
            SpareCopyStatus.Newer => "in a form of a newer version of Osmium, not used",
            _ => "none",
        };

        private static int Explain(Args a)
        {
            if (a.Positional.Count < 1) return Fail("usage: osmium explain <archive>");
            using var r = Open(a, a.Positional[0]);
            if (!r.Index.Metadata.TryGetValue("plan", out var json)) return Fail("this archive has no plan log (made with --no-plan-log)");
            foreach (var line in Osmium.Core.Text.PlanLogText.Lines(json)) Console.WriteLine(line);
            return 0;
        }

        private static int Analyze(Args a)
        {
            var scan = Scanner.Scan(a.Positional);
            foreach (var f in scan.Files)
            {
                var an = Sniffer.Analyze(f.FullPath, 32);
                Console.WriteLine($"{f.RelPath}  [{Fmt.Bytes(f.Size)}]");
                Console.WriteLine($"  {an.Summary}");
                foreach (var ev in an.Evidence) Console.WriteLine($"    · {ev}");
            }
            return 0;
        }

        // ------------------------------------------------------------ lab / tune

        private static async Task<int> Lab(Args a, CancellationToken ct)
        {
            if (a.Positional.Count < 1) return Fail("usage: osmium lab <file> [--profile insane] [--sample 4M]");
            var path = a.Positional[0];
            var profile = Profile.ByName(a.Get("profile", "insane"));
            var an = Sniffer.Analyze(path, profile.SampleWindows);
            long sampleLen = a.Size("sample", 4L << 20);
            if (new FileInfo(path).Length == 0)
            {
                Console.WriteLine($"{path}: empty file, nothing to measure.");
                return 0;
            }
            byte[] data;
            using (var h = File.OpenHandle(path))
                data = new FileInfo(path).Length <= sampleLen ? File.ReadAllBytes(path) : Sniffer.SampleBody(h, new FileInfo(path).Length, (int)(sampleLen / 65536));
            var reg = MethodRegistry.Default;
            var specs = a.Get("candidates") is { } c
                ? c.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s => PipelineSpec.Parse(s.Trim(), reg)).ToList()
                : Candidates.For(an.Class, an, profile, reg);
            Console.WriteLine($"{path}: {an.Summary}");
            Console.WriteLine($"Sample: {Fmt.Bytes(data.Length)}, {specs.Count} candidate(s)\n");
            Console.WriteLine($"{"size",12} {"ratio",8} {"enc MB/s",9} {"dec MB/s",9}  pipeline");
            var rows = new List<(PipelineSpec s, long size, double enc, double dec)>();
            foreach (var s in specs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var sw = Stopwatch.StartNew();
                    var (d, payload) = PipelineExecutor.Encode(s, data, new CodecContext { Token = ct });
                    double te = sw.Elapsed.TotalSeconds; sw.Restart();
                    var back = PipelineExecutor.Decode(d, payload, new CodecContext { Token = ct });
                    double td = sw.Elapsed.TotalSeconds;
                    if (!back.AsSpan().SequenceEqual(data)) throw new InvalidOperationException("round-trip mismatch");
                    rows.Add((s, payload.Length, data.Length / 1e6 / Math.Max(te, 1e-6), data.Length / 1e6 / Math.Max(td, 1e-6)));
                    var row = rows[^1];
                    Console.WriteLine($"{row.size,12:N0} {(double)row.size / data.Length,8:P2} {row.enc,9:F2} {row.dec,9:F2}  {s}");
                }
                catch (Exception e) when (e is not OperationCanceledException) { Console.WriteLine($"{"FAILED",12}  {s}: {e.Message}"); }
            }
            await Task.CompletedTask;
            if (rows.Count == 0) return Fail("no candidate compressed the sample.");
            var best = rows.MinBy(r => r.size);
            Console.WriteLine($"\nBest: {best.s}  ({Fmt.Bytes(best.size)}, {(double)best.size / data.Length:P2})");
            return 0;
        }

        private static async Task<int> Tune(Args a, CancellationToken ct)
        {
            if (a.Positional.Count < 1) return Fail("usage: osmium tune <file> [--profile insane] [--export-rule rules.json]");
            var path = Path.GetFullPath(a.Positional[0]);
            var profile = Profile.ByName(a.Get("profile", "insane"));
            var scan = Scanner.Scan([path]);
            var po = PlanOptionsFrom(a, profile with { RaceTopTwo = false }, Console.WriteLine, tuning: true);
            var plan = await new Planner(po).BuildAsync(scan, ct);
            foreach (var line in plan.Groups.SelectMany(g => g.Explain)) Console.WriteLine(line);
            var g = plan.Groups.FirstOrDefault();
            if (g?.Spec is null) return Fail("nothing to tune");
            // A file larger than one block is measured on a sample of a block's size, as a block of it would be.
            long size = new FileInfo(path).Length, cap = po.BlockCap ?? profile.BlockCap;
            byte[] raw;
            if (size <= cap) raw = File.ReadAllBytes(path);
            else
                using (var h = File.OpenHandle(path))
                    raw = Sniffer.SampleBody(h, size, (int)Math.Max(1, cap / 65536));
            var (_, payload) = PipelineExecutor.Encode(g.Spec, raw, new CodecContext { Token = ct });
            Console.WriteLine($"\nBest pipeline: {g.Spec}\n{(size <= cap ? "Full file" : $"Sample of {Fmt.Bytes(size)}")}: {Fmt.Bytes(raw.Length)} → {Fmt.Bytes(payload.Length)} ({(double)payload.Length / Math.Max(1, raw.Length):P2})");
            if (a.Get("export-rule") is { } rf)
            {
                var rs = File.Exists(rf) ? RuleSet.Load(rf) : new RuleSet();
                string id = "tuned-" + Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
                rs.Rules.RemoveAll(r => r.Id == id);   // tuning the file again replaces its rule
                rs.Rules.Add(new Rule
                {
                    Id = id,
                    Description = $"Tuned by 'osmium tune' ({profile.Name})",
                    Match = new RuleMatch { Globs = ["**/" + Path.GetFileName(path)] },
                    Actions = new RuleActions { Pipeline = g.Spec.ToString(), Solid = "own" },
                    Origin = new RuleOrigin { Type = "tuned", At = DateTime.UtcNow, OriginalSize = raw.Length, MeasuredSize = payload.Length },
                });
                rs.Save(rf);
                Console.WriteLine($"Rule written to {rf}");
            }
            return 0;
        }

        // ------------------------------------------------------------ catalog

        private static int Methods()
        {
            foreach (var m in MethodRegistry.Default.All)
            {
                Console.WriteLine($"{m.Name,-10} {m.Kind,-6} {m.DisplayName}{(m.Experimental ? " [experimental]" : "")}");
                Console.WriteLine($"           {m.Description}");
                foreach (var p in m.Params)
                    Console.WriteLine($"           {p.Name,-9} {p.Min}..{p.Max} (default {(p.Type == ParamType.Size ? ParamValues.FormatSize(p.Default) : p.Default)})  {p.Label}");
            }
            return 0;
        }

        private static int Profiles()
        {
            foreach (var p in Profile.All) Console.WriteLine($"{p.Name,-11} {p.Description}");
            return 0;
        }

        private static int RulesCmd(Args a)
        {
            if (a.Positional.Count < 2 || a.Positional[0] != "check") return Fail("usage: osmium rules check <rules.json>");
            var rs = RuleSet.Load(a.Positional[1]);
            var problems = rs.Check(MethodRegistry.Default);
            foreach (var p in problems) Console.WriteLine("problem: " + p);
            Console.WriteLine(problems.Count == 0 ? $"OK — {rs.Rules.Count} rule(s)." : $"{problems.Count} problem(s).");
            return problems.Count == 0 ? 0 : 1;
        }
    }

    internal sealed class ProgressLine(bool quiet)
    {
        private DateTime _last;
        private int _len;
        public void Update(string text)
        {
            if (quiet || Console.IsOutputRedirected) return;
            var now = DateTime.UtcNow;
            if ((now - _last).TotalMilliseconds < 150) return;
            _last = now;
            lock (this)
            {
                text = DisplayText.Truncate(text, 110);
                Console.Write("\r" + text.PadRight(_len));
                _len = text.Length;
            }
        }
        public void Done()
        {
            if (quiet || Console.IsOutputRedirected || _len == 0) return;
            Console.Write("\r" + new string(' ', _len) + "\r");
            _len = 0;
        }
    }

    internal static class Fmt
    {
        public static string Bytes(long b) => Units.Size(b, SizeStyle.Binary);
        public static string Pct(long a, long b) => b <= 0 ? "" : $"{100.0 * a / b:F0}%";
        public static string Duration(double s) => Units.WordDuration(s);
    }
}
