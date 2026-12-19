using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Ro3Emu.ClientPatching;

/// <summary>
/// Repoints the RO3 client (the PC build) at an emulator by rewriting string literals in managed DLLs:
///   SDK login URL and server list URL (Happyengine.Network Obf_dI + callers, Assembly-CSharp MetaSDKUtil);
///   GMT origin (Assembly-CSharp GMT.GMTManager, Lua GMTUrl()) and the gift card POST guard (Obf_dI);
///   gate RSA public key (Phonest.Common Utils.GenEncryptKeyFromToken);
///   and makes internal the private members the client's own code uses where they are not visible (AccessFixPatch).
/// Originals are copied once to &lt;client&gt;\ro3emu-backup and every patch starts from them, so it is repeatable.
/// New DLLs are staged, checked and journalled before any replaces its Managed copy (<see cref="ReplaceManaged"/>), so
/// an interrupted patch can never make one of our DLLs the "original" that restore brings back.
/// Lua and proto are untouched (they are RSA-signed and checked by RO3.ClientSecurity).
/// </summary>
public static class ClientPatcher
{
    private const string LoginPath = "/sdk/login";
    private const string ServerListPath = "/serverlist/v2/168/serverlist.json";
    private const string ServerListPathAndQuery = ServerListPath + "?inline=true&force_refresh=true";
    private const string PemMarker = "-----BEGIN RSA PUBLIC KEY-----";

    /// <summary>
    /// Lua LC_RedemptionCodeManager.UseGiftCard posts to GMTUrl() + this; HttpNetworkManager sends the POST only when
    /// Obf_dI.RecoveryRedemption_IsAllowedPost finds the URL equal (Ordinal) to its literal origin + this.
    /// </summary>
    private const string GiftCardPath = "/gift-card/use/v2";

    /// <summary>
    /// GMTUrl() is GMTManager.Obf_wCA: RegionalBootstrap.RewriteUrl(origin literal); its notice GET (Obf_VCA) builds on
    /// the same literal. RewriteUrl and NormalizeForGuard (RO3.SealedLoginFallback.SealedRuntimeSession) only map URLs
    /// under the publisher's own origins and return any other URL unchanged, so the server's origin goes through as is.
    /// </summary>
    private const string GmtManagerType = "GMT.GMTManager";

    internal static readonly string[] PatchedFiles = ["Happyengine.Network.dll", "Assembly-CSharp.dll", "Phonest.Common.dll", "Happyengine.Base.Runtime.dll", "Unity.TextMeshPro.dll", "HUD.dll", "HappyEngine.Resource.dll", "UnityEngine.UI.dll", "UnityEngine.CoreModule.dll"];

    /// <summary>--verbose: GS_Debug.ShowLog always true, so the Lua debug logs (Lua_Debug reads it) reach Player.log.</summary>
    public static bool VerboseLogs { get; set; }

    private static string ForceShowLog(ModuleDefinition module)
    {
        var debug = module.GetType("HappyEngine.GS_Debug") ?? throw new InvalidOperationException("GS_Debug not found");
        var getter = debug.Properties.Single(p => p.Name == "ShowLog").GetMethod;
        getter.Body.Instructions.Clear();
        var il = getter.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Ret));
        return "GS_Debug.ShowLog -> true";
    }

    private const string HooksFile = "Ro3Emu.ClientHooks.dll";
    private const string LocFile = "Ro3Emu.Loc.dll";

    /// <summary>
    /// The patched DLLs' SHA-256 as last written, one "file\thash" per line in the backup folder. A Managed DLL that
    /// matches neither this nor its backup was replaced by someone else: a game update (the Genesis launcher or
    /// RO3Emu.exe update), so it is the new original and becomes the backup, unless it could be our own output
    /// (<see cref="ReplaceManaged"/>).
    /// </summary>
    private const string PatchedRecord = "patched.sha256";

    /// <summary>
    /// Written (and flushed) in the backup folder before the first staged DLL replaces its Managed copy, removed once
    /// <see cref="PatchedRecord"/> is updated; "file\thash" of every staged DLL. While it exists those hashes are ours,
    /// whatever the record says: an interrupted patch leaves some new DLLs under an old record.
    /// </summary>
    private const string PatchJournal = "patching.journal";

    /// <summary>A patched DLL is first written as &lt;Managed&gt;\X.dll + this, checked, then renamed over X.dll.</summary>
    internal const string StagedSuffix = ".ro3emu-new";

    /// <summary>An empty type every DLL the patcher writes carries, so its output is recognisable without the record.</summary>
    internal const string MarkerNamespace = "Ro3Emu", MarkerType = "PatchedByRo3Emu";

    /// <param name="purchaseUrl">Where the client's purchase links go (<see cref="OpenUrlPatch"/>); null: they open nothing.</param>
    public static void Patch(string clientDir, string serverBaseUrl, string publicKeyPem, string? hooksDll = null, string? locDll = null, string? purchaseUrl = null)
    {
        var managed = ManagedDir(clientDir);
        string pem = publicKeyPem.Replace("\r\n", "\n").Trim();
        if (!pem.StartsWith(PemMarker, StringComparison.Ordinal)) throw new ArgumentException("the key file is not a PKCS#1 'RSA PUBLIC KEY' PEM");
        if (purchaseUrl != null && !OpenUrlPatch.IsPurchaseUrl(purchaseUrl)) throw new ArgumentException($"the purchase address '{purchaseUrl}' is not an http or https address");

        var rules = Rules(serverBaseUrl, pem);
        hooksDll ??= DefaultHooksDll();
        if (!File.Exists(hooksDll)) throw new FileNotFoundException("build src/Ro3Emu.ClientHooks first", hooksDll);
        locDll ??= Embedded(LocFile, "Ro3Emu.Loc");
        if (!File.Exists(locDll)) throw new FileNotFoundException("build src/Ro3Emu.Loc first", locDll);
        File.Copy(hooksDll, Path.Combine(managed, HooksFile), overwrite: true);
        Console.WriteLine($"installed {HooksFile}");
        if (purchaseUrl != null)
        {
            OpenUrlPatch.SetPurchaseUrl(Path.Combine(managed, HooksFile), purchaseUrl);
            Console.WriteLine($"purchase links go to {purchaseUrl}");
        }
        File.Copy(locDll, Path.Combine(managed, LocFile), overwrite: true);
        Console.WriteLine($"installed {LocFile}");

        ReplaceManaged(clientDir, (file, source, destination) =>
            RewriteStrings(clientDir, file, source, destination, rules, Extra(file, hooksDll, locDll)));

        var missing = rules.Where(r => r.Hits == 0).Select(r => r.Description).ToList();
        if (missing.Count > 0) throw new InvalidOperationException($"literal not found: {string.Join(" | ", missing)} "
            + "(a client build this patcher does not know; open an issue with .ro3-update/installed-release.txt)");
        Console.WriteLine($"client hosts replaced: {string.Join(", ", rules.SelectMany(r => r.Hosts).Distinct())}");
        Console.WriteLine($"client now talks to {serverBaseUrl}; do not run RO3Launcher.exe on this copy (its repair restores the originals)");
    }

    /// <summary>
    /// The edits a patched DLL gets beyond the literal rewrites. UnityEngine.CoreModule always gets the purchase link
    /// redirect: with no purchase address the publisher's store links open nothing (issue #147).
    /// </summary>
    internal static Func<ModuleDefinition, string>? Extra(string file, string hooksDll, string locDll) => file switch
    {
        "Assembly-CSharp.dll" => m => RedirectChat(m, hooksDll) + "; " + VoiceStubPatch.Patch(m, hooksDll) + "; " + VoiceEnablePatch.Patch(m)
            + "; " + TextSink.PatchLanguageGet(m, locDll) + "; " + TextSink.PatchMeshUi(m, locDll) + "; " + HudSpritePatch.Patch(m, hooksDll),
        "Happyengine.Base.Runtime.dll" when VerboseLogs => ForceShowLog,
        "Unity.TextMeshPro.dll" => m => TextSink.PatchTmp(m, locDll, hooksDll),
        "HUD.dll" => m => TextSink.PatchHud(m, locDll),
        "HappyEngine.Resource.dll" => m => TextSink.PatchLauncher(m, locDll),
        "UnityEngine.UI.dll" => m => ImageSwapPatch.Patch(m, hooksDll),
        "UnityEngine.CoreModule.dll" => m => OpenUrlPatch.Patch(m, hooksDll),
        _ => null,
    };

    /// <summary>
    /// Brings every patched DLL from its pristine backup to its new Managed copy without ever losing an original:
    /// - **Backup:** the first run copies each original to ro3emu-backup. Later a Managed DLL that matches neither the
    ///   record nor its backup is a game update and becomes the new backup, unless it could be our own output (named
    ///   in an unfinished journal, carrying the marker type, or referencing our hooks/Loc DLLs, or unreadable).
    /// - **Stage:** <paramref name="produce"/>(file, backup, staged) writes each new DLL next to its target; every
    ///   staged file must load as an assembly before any target is touched.
    /// - **Journal, replace, record:** the journal names the staged hashes before the first rename; the record is
    ///   rewritten and the journal removed only after the last one.
    /// </summary>
    /// <param name="stepForTest">Called with "staged" and "replaced:&lt;file&gt;"; a test throws from it to interrupt.</param>
    internal static void ReplaceManaged(string clientDir, Action<string, string, string> produce, Action<string>? stepForTest = null)
    {
        var managed = ManagedDir(clientDir);
        var backup = BackupDir(clientDir);
        Directory.CreateDirectory(backup);
        RemoveStaged(managed);
        var record = ReadRecord(backup);
        var journalPath = Path.Combine(backup, PatchJournal);
        var unfinished = ReadPairs(journalPath);
        foreach (var file in PatchedFiles)
        {
            var saved = Path.Combine(backup, file);
            var current = Path.Combine(managed, file);
            if (!File.Exists(saved))
            {
                if (IsOurOutput(current, unfinished, file))
                    throw new InvalidOperationException($"{file} in Managed may be RO3Emu's patched output and there is no original in {backup}; "
                        + "repair the client with the Genesis launcher, then patch again");
                CopyAtomically(current, saved);
                Console.WriteLine($"backed up {file}");
            }
            else if (record.TryGetValue(file, out var written) && Sha256(current) is var now && now != written && now != Sha256(saved))
            {
                if (IsOurOutput(current, unfinished, file))
                {
                    Console.WriteLine($"{file} was left by an interrupted patch, not a game update: the original backup is kept");
                    continue;
                }
                CopyAtomically(current, saved);
                Console.WriteLine($"backed up {file} again: the game updated it");
            }
        }

        var staged = PatchedFiles.Select(f => (File: f, Temp: Path.Combine(managed, f) + StagedSuffix, Target: Path.Combine(managed, f))).ToList();
        try
        {
            foreach (var s in staged)
            {
                produce(s.File, Path.Combine(backup, s.File), s.Temp);
                using (var file = new FileStream(s.Temp, FileMode.Open, FileAccess.ReadWrite)) file.Flush(flushToDisk: true);
            }
            foreach (var s in staged)
            {
                try { using var check = AssemblyDefinition.ReadAssembly(s.Temp, new ReaderParameters { InMemory = true }); }
                catch (Exception e) when (e is BadImageFormatException or IOException)
                {
                    throw new InvalidOperationException($"the patched {s.File} does not load ({e.Message}); the client was not changed", e);
                }
            }
            stepForTest?.Invoke("staged");

            // Earlier unfinished journals are kept in the new one: their DLLs may still be on disk if this run stops too.
            var journal = unfinished.Select(p => p.Key + "\t" + p.Value).ToList();
            journal.AddRange(staged.Select(s => s.File + "\t" + Sha256(s.Temp)));
            WriteDurably(journalPath, journal);
            foreach (var s in staged)
            {
                File.Move(s.Temp, s.Target, overwrite: true);
                stepForTest?.Invoke("replaced:" + s.File);
            }
            WriteDurably(Path.Combine(backup, PatchedRecord), PatchedFiles.Select(f => f + "\t" + Sha256(Path.Combine(managed, f))));
            File.Delete(journalPath);
        }
        finally
        {
            RemoveStaged(managed);
        }
    }

    /// <summary>
    /// Whether a Managed DLL could have been written by this patcher, so it must never become the original backup:
    /// a hash an unfinished patch staged, our marker type, a reference to our hooks/Loc DLLs (patches before the
    /// marker), or a file that does not even load (a write cut short).
    /// </summary>
    private static bool IsOurOutput(string path, List<KeyValuePair<string, string>> unfinished, string file)
    {
        var hash = Sha256(path);
        if (unfinished.Any(p => string.Equals(p.Key, file, StringComparison.OrdinalIgnoreCase) && p.Value == hash)) return true;
        try
        {
            using var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { InMemory = true });
            return IsMarked(assembly.MainModule)
                || assembly.MainModule.AssemblyReferences.Any(r => r.Name is "Ro3Emu.ClientHooks" or "Ro3Emu.Loc");
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or InvalidOperationException)
        {
            return true;
        }
    }

    internal static bool IsMarked(ModuleDefinition module) => module.GetType(MarkerNamespace, MarkerType) != null;

    /// <summary>Adds the marker type (an empty static class) unless the module has it.</summary>
    internal static void Mark(ModuleDefinition module)
    {
        if (IsMarked(module)) return;
        module.Types.Add(new TypeDefinition(MarkerNamespace, MarkerType,
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, module.TypeSystem.Object));
    }

    private static void RemoveStaged(string managed)
    {
        foreach (var file in PatchedFiles)
        {
            var staged = Path.Combine(managed, file) + StagedSuffix;
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    /// <summary>Copies through a temporary name, so the target is either the old file or a complete copy.</summary>
    private static void CopyAtomically(string source, string target)
    {
        var temp = target + ".tmp";
        File.Copy(source, temp, overwrite: true);
        using (var file = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite)) file.Flush(flushToDisk: true);
        File.Move(temp, target, overwrite: true);
    }

    private static void WriteDurably(string path, IEnumerable<string> lines)
    {
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var writer = new StreamWriter(file, leaveOpen: true)) foreach (var line in lines) writer.WriteLine(line);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public static void Restore(string clientDir)
    {
        var managed = ManagedDir(clientDir);
        var backup = BackupDir(clientDir);
        RemoveStaged(managed);
        foreach (var file in PatchedFiles)
        {
            var saved = Path.Combine(backup, file);
            if (!File.Exists(saved)) continue;
            File.Copy(saved, Path.Combine(managed, file), overwrite: true);
            Console.WriteLine($"restored {file}");
        }
        foreach (var extra in new[] { HooksFile, LocFile })
        {
            var installed = Path.Combine(managed, extra);
            if (!File.Exists(installed)) continue;
            File.Delete(installed);
            Console.WriteLine($"removed {extra}");
        }
        // The English map RO3Emu.exe writes from the client's own tables (a hand-made override file is kept).
        var map = Path.Combine(clientDir, "ro3emu", "loc_en.tsv");
        if (IsGeneratedLocMap(map))
        {
            File.Delete(map);
            Console.WriteLine("removed ro3emu\\loc_en.tsv");
        }
    }

    /// <summary>Whether <paramref name="path"/> exists and its first line says RO3Emu generated it (a hand-made map is kept).</summary>
    public static bool IsGeneratedLocMap(string path) =>
        File.Exists(path) && File.ReadLines(path).FirstOrDefault()?.StartsWith(GeneratedLocHeader, StringComparison.Ordinal) == true;

    /// <summary>The first line of a generated loc_en.tsv (Ro3Emu.DataExport.LocMapBuilder).</summary>
    public const string GeneratedLocHeader = "# zh\ten - generated by";

    /// <summary>
    /// The literals the patch rewrites, recognised by their role, not by the publisher's host: the publisher moved hosts
    /// between releases (52.8.99.195 and server.playragnarok3.com until 7 Oct 2026, server.genesis3.is from 16 Oct).
    /// </summary>
    internal static List<Rule> Rules(string serverBaseUrl, string pem) =>
    [
        new("SDK login URL (any host)/sdk/login", v => UrlPath(v) == LoginPath, serverBaseUrl + LoginPath),
        new("server list URL (any host)" + ServerListPath, v => UrlPath(v) == ServerListPath, serverBaseUrl + ServerListPathAndQuery),
        new(PemMarker, v => v.Contains(PemMarker, StringComparison.Ordinal), pem),
        new("GMT origin (any host) in " + GmtManagerType, IsOrigin, serverBaseUrl, GmtManagerType),
        new("gift card URL (any host)" + GiftCardPath, v => UrlPath(v) == GiftCardPath, serverBaseUrl + GiftCardPath),
    ];

    /// <summary>
    /// Whether this patcher and these client DLLs fit the client, without writing anything: the literals the patch
    /// rewrites and the types it edits are there, and every type and member the hooks and Loc DLLs use exists in the
    /// client's assemblies. Returns the problems found (empty = fine).
    /// </summary>
    public static List<string> Check(string clientDir, string? hooksDll = null, string? locDll = null)
    {
        var managed = ManagedDir(clientDir);
        var problems = new List<string>();
        var rules = Rules("http://127.0.0.1", PemMarker);
        hooksDll ??= DefaultHooksDll();
        locDll ??= Embedded(LocFile, "Ro3Emu.Loc");
        foreach (var file in PatchedFiles)
        {
            var source = File.Exists(Path.Combine(BackupDir(clientDir), file)) ? Path.Combine(BackupDir(clientDir), file) : Path.Combine(managed, file);
            if (!File.Exists(source)) { problems.Add($"{file} is missing"); continue; }
            using var assembly = AssemblyDefinition.ReadAssembly(source, new ReaderParameters { InMemory = true });
            foreach (var (type, _, value) in Literals(assembly))
                foreach (var rule in rules.Where(r => r.Applies(type, value))) rule.Hits++;
            if (file == "Assembly-CSharp.dll" && assembly.MainModule.GetType("NetworkLib.NW_ChatNetworkManager") == null) problems.Add("NW_ChatNetworkManager not found");
            if (file == "Assembly-CSharp.dll")
            {
                // In memory only: do the voice stub (and its calls into the hooks DLL) and the voice UI switch fit this build.
                try { VoiceStubPatch.Patch(assembly.MainModule, File.Exists(hooksDll) ? hooksDll : null); }
                catch (InvalidOperationException e) { problems.Add(e.Message); }
                try { VoiceEnablePatch.Patch(assembly.MainModule); }
                catch (InvalidOperationException e) { problems.Add(e.Message); }
            }
            if (file == "Unity.TextMeshPro.dll" && assembly.MainModule.GetType("TMPro.TMP_Text") == null) problems.Add("TMPro.TMP_Text not found");
            if (file == "UnityEngine.CoreModule.dll")
            {
                // In memory only: does the purchase link redirect (and its call into the hooks DLL) fit this build.
                try { OpenUrlPatch.Patch(assembly.MainModule, File.Exists(hooksDll) ? hooksDll : null); }
                catch (InvalidOperationException e) { problems.Add(e.Message); }
            }
        }
        problems.AddRange(rules.Where(r => r.Hits == 0).Select(r => "literal not found: " + r.Description));

        foreach (var dll in new[] { hooksDll, locDll })
        {
            if (!File.Exists(dll)) { problems.Add($"{Path.GetFileName(dll)} is missing"); continue; }
            problems.AddRange(UnresolvedReferences(dll, managed).Select(r => $"{Path.GetFileName(dll)}: {r} not in this client"));
        }
        return problems;
    }

    /// <summary>The type and member references of <paramref name="dll"/> that the client's assemblies do not define.</summary>
    public static List<string> UnresolvedReferences(string dll, string managedDir)
    {
        // Only the client's folder and the DLL's own: never this tool's runtime, which has assemblies of the same names.
        using var resolver = new FolderResolver([managedDir, Path.GetDirectoryName(Path.GetFullPath(dll))!]);
        using var assembly = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.MainModule.GetTypeReferences())
        {
            try { if (type.Resolve() == null) missing.Add(type.FullName); }
            catch (AssemblyResolutionException e) { missing.Add($"{type.FullName} (assembly {e.AssemblyReference.Name})"); }
        }
        foreach (var member in assembly.MainModule.GetMemberReferences())
        {
            try
            {
                if (member.DeclaringType is ArrayType) continue; // array Get/Set/Address are runtime methods
                if (member.Resolve() == null) missing.Add(member.FullName);
            }
            catch (AssemblyResolutionException e) { missing.Add($"{member.FullName} (assembly {e.AssemblyReference.Name})"); }
        }
        return [.. missing];
    }

    /// <summary>Resolves assemblies by file name in the given folders only.</summary>
    private sealed class FolderResolver(string[] folders) : IAssemblyResolver
    {
        private readonly Dictionary<string, AssemblyDefinition> _loaded = new(StringComparer.OrdinalIgnoreCase);

        public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, new ReaderParameters());

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (_loaded.TryGetValue(name.Name, out var cached)) return cached;
            var path = folders.Select(f => Path.Combine(f, name.Name + ".dll")).FirstOrDefault(File.Exists)
                ?? throw new AssemblyResolutionException(name);
            var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this, InMemory = true });
            _loaded[name.Name] = assembly;
            return assembly;
        }

        public void Dispose()
        {
            foreach (var a in _loaded.Values) a.Dispose();
            _loaded.Clear();
        }
    }

    private static Dictionary<string, string> ReadRecord(string backup)
    {
        var record = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, hash) in ReadPairs(Path.Combine(backup, PatchedRecord))) record[file] = hash;
        return record;
    }

    /// <summary>The "file\thash" lines of a record or journal (empty if there is none).</summary>
    private static List<KeyValuePair<string, string>> ReadPairs(string path)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        if (!File.Exists(path)) return pairs;
        foreach (var line in File.ReadAllLines(path))
        {
            var cells = line.Split('\t');
            if (cells.Length == 2) pairs.Add(new(cells[0], cells[1]));
        }
        return pairs;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <summary>Lists every string literal in every managed DLL that contains one of the needles.</summary>
    public static void Scan(string clientDir, string[] needles)
    {
        var managed = ManagedDir(clientDir);
        foreach (var path in Directory.EnumerateFiles(managed, "*.dll"))
        {
            AssemblyDefinition assembly;
            try { assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { InMemory = true }); }
            catch (BadImageFormatException) { continue; }
            using (assembly)
            {
                foreach (var (_, where, value) in Literals(assembly))
                {
                    if (needles.Any(n => value.Contains(n, StringComparison.OrdinalIgnoreCase)))
                        Console.WriteLine($"{Path.GetFileName(path)}  {where}  \"{Shorten(value, 120)}\"");
                }
            }
        }
    }

    /// <summary>Lists the methods of a type (optionally only those named <paramref name="method"/>) in a client DLL.</summary>
    public static void Members(string clientDir, string dll, string type, string? method)
    {
        var path = File.Exists(Path.Combine(BackupDir(clientDir), dll)) ? Path.Combine(BackupDir(clientDir), dll) : Path.Combine(ManagedDir(clientDir), dll);
        using var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { InMemory = true });
        foreach (var t in assembly.MainModule.GetTypes().Where(t => t.FullName == type || t.Name == type))
            foreach (var m in t.Methods.Where(m => method == null || m.Name == method))
                Console.WriteLine($"{t.FullName}::{m.Name}({string.Join(", ", m.Parameters.Select(p => p.ParameterType.Name + " " + p.Name))}) static={m.IsStatic} body={m.HasBody}");
    }

    /// <summary>
    /// A literal rewrite: every literal <paramref name="Match"/> accepts becomes <paramref name="Replacement"/>; with
    /// <paramref name="InType"/>, only in that type's members and its nested types' (closures, iterators).
    /// </summary>
    internal sealed record Rule(string Description, Func<string, bool> Match, string Replacement, string? InType = null)
    {
        public int Hits { get; set; }
        /// <summary>The hosts of the URLs replaced, for the log.</summary>
        public HashSet<string> Hosts { get; } = [];

        /// <summary>Whether <paramref name="value"/>, a literal in a member of <paramref name="type"/>, is one this rule rewrites.</summary>
        public bool Applies(TypeDefinition type, string value) => Match(value) && (InType == null || Within(type, InType));

        public bool Matches(TypeDefinition type, string value)
        {
            if (!Applies(type, value)) return false;
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri)) Hosts.Add(uri.Host);
            return true;
        }

        private static bool Within(TypeDefinition? type, string fullName)
        {
            for (; type != null; type = type.DeclaringType)
                if (type.FullName == fullName) return true;
            return false;
        }
    }

    /// <summary>Whether a literal is an absolute http(s) origin and nothing more ("https://host", no slash, path or query).</summary>
    private static bool IsOrigin(string value) =>
        UrlPath(value) == "/" && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && string.Equals(value, uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    /// <summary>The path of an absolute http(s) URL literal, else null.</summary>
    private static string? UrlPath(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsolutePath : null;

    /// <summary>
    /// Chat runs on Tencent IM only. NW_ChatNetworkManager.Init (Obf_iXC) is rewritten to wrap our
    /// ServerImAdapter instead of the Tencent adapter, and the server app-id check (Obf_IXC, Lua ValidateServerSdkAppId)
    /// always passes. Everything Lua sees stays the same.
    /// </summary>
    private static string RedirectChat(ModuleDefinition module, string hooksDll)
    {
        var manager = module.GetType("NetworkLib.NW_ChatNetworkManager") ?? throw new InvalidOperationException("NW_ChatNetworkManager not found");
        var init = manager.Methods.Single(m => m.Name == "Obf_iXC" && m.Parameters.Count == 0);
        var validate = manager.Methods.Single(m => m.Name == "Obf_IXC" && m.Parameters.Count == 1);
        var wrapper = manager.Fields.Single(f => f.Name == "Obf_rDb");
        var active = manager.Fields.Single(f => f.Name == "Obf_tDb");
        var wrapperCtor = module.ImportReference(wrapper.FieldType.Resolve().Methods.Single(m => m.IsConstructor && m.Parameters.Count == 1));

        using var hooks = AssemblyDefinition.ReadAssembly(hooksDll, new ReaderParameters { InMemory = true });
        var adapterCtor = module.ImportReference(hooks.MainModule.GetType("Ro3Emu.ClientHooks.ServerImAdapter").Methods.Single(m => m.IsConstructor && !m.IsStatic));

        // Init(): if (!active) { wrapper = new Obf_Ci(new ServerImAdapter()); active = true; }
        init.Body.Instructions.Clear();
        init.Body.ExceptionHandlers.Clear();
        init.Body.Variables.Clear();
        var il = init.Body.GetILProcessor();
        var end = il.Create(OpCodes.Ret);
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, active));
        il.Append(il.Create(OpCodes.Brtrue, end));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Newobj, adapterCtor));
        il.Append(il.Create(OpCodes.Newobj, wrapperCtor));
        il.Append(il.Create(OpCodes.Stfld, wrapper));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Stfld, active));
        il.Append(end);

        // ValidateServerSdkAppId(string): return true;
        validate.Body.Instructions.Clear();
        validate.Body.ExceptionHandlers.Clear();
        validate.Body.Variables.Clear();
        var vil = validate.Body.GetILProcessor();
        vil.Append(vil.Create(OpCodes.Ldc_I4_1));
        vil.Append(vil.Create(OpCodes.Ret));
        return "chat -> ServerImAdapter";
    }

    private static readonly string[] FallbackConfigs = ["Release", "Debug"];

    /// <summary>The hooks DLL ships inside the host tool (EmbeddedResource); a repo build is the fallback for development.</summary>
    private static string DefaultHooksDll() => Embedded(HooksFile, "Ro3Emu.ClientHooks");

    /// <summary>A client-side DLL embedded in the host tool or this assembly, extracted to a temp file; a repo build is the fallback.</summary>
    internal static string Embedded(string fileName, string project, System.Reflection.Assembly? resourceAssembly = null)
    {
        using (var embedded = OpenEmbeddedResource(fileName, resourceAssembly))
        {
            if (embedded != null)
            {
                var extracted = Path.Combine(Path.GetTempPath(), "ro3emu-" + fileName);
                using (var file = File.Create(extracted)) embedded.CopyTo(file);
                return extracted;
            }
        }
        return FindDevBuild(AppContext.BaseDirectory, project, fileName) ?? Path.Combine(AppContext.BaseDirectory, fileName);
    }

    internal static string? FindDevBuild(string baseDirectory, string project, string fileName)
    {
        for (var dir = new DirectoryInfo(baseDirectory); dir != null; dir = dir.Parent)
        {
            string? newest = null;
            DateTime newestWriteUtc = DateTime.MinValue;
            foreach (var config in FallbackConfigs)
            {
                var candidate = Path.Combine(dir.FullName, "src", project, "bin", config, "netstandard2.1", fileName);
                if (!File.Exists(candidate)) continue;
                var writeUtc = File.GetLastWriteTimeUtc(candidate);
                if (newest == null || writeUtc > newestWriteUtc)
                {
                    newest = candidate;
                    newestWriteUtc = writeUtc;
                }
            }
            if (newest != null) return newest;
        }
        return null;
    }

    private static Stream? OpenEmbeddedResource(string fileName, System.Reflection.Assembly? resourceAssembly)
    {
        System.Reflection.Assembly?[] candidates = [resourceAssembly, System.Reflection.Assembly.GetEntryAssembly(), typeof(ClientPatcher).Assembly];
        foreach (var assembly in candidates)
        {
            if (assembly?.GetManifestResourceStream(fileName) is { } stream) return stream;
        }
        return null;
    }

    /// <summary>Loads the pristine DLL from the backup, rewrites matching literals, writes it into Managed if anything changed.</summary>
    private static void RewriteStrings(string clientDir, string file, string source, string destination, List<Rule> rules, Func<ModuleDefinition, string>? extra = null)
    {
        using var resolver = new DefaultAssemblyResolver(); // disposing closes the DLLs it opened in Managed
        resolver.AddSearchDirectory(ManagedDir(clientDir));
        using var assembly = AssemblyDefinition.ReadAssembly(source, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
        var changed = RewriteLiterals(assembly.MainModule, rules);

        if (extra != null) changed.Add(extra(assembly.MainModule));
        changed.AddRange(AccessFixPatch.Patch(assembly.MainModule).Select(member => "made internal: " + member));

        if (changed.Count == 0)
        {
            File.Copy(source, destination, overwrite: true);
            Console.WriteLine($"{file}: nothing to patch (original kept)");
            return;
        }
        Mark(assembly.MainModule);
        assembly.Write(destination);
        Console.WriteLine($"patched {file}: {changed.Count} literal(s)");
        foreach (var where in changed) Console.WriteLine($"    {Shorten(where, 150)}");
    }

    /// <summary>
    /// Replaces every string literal (field constant or ldstr) of <paramref name="module"/> that a rule accepts, the
    /// first rule that does; returns the members changed, one entry per literal.
    /// </summary>
    internal static List<string> RewriteLiterals(ModuleDefinition module, IReadOnlyList<Rule> rules)
    {
        var changed = new List<string>();

        string? Replace(TypeDefinition type, string where, string value)
        {
            var rule = rules.FirstOrDefault(r => r.Matches(type, value));
            if (rule == null) return null;
            rule.Hits++;
            changed.Add(where);
            return rule.Replacement;
        }

        foreach (var type in module.GetTypes())
        {
            foreach (var field in type.Fields)
            {
                if (field.HasConstant && field.Constant is string s && Replace(type, field.FullName, s) is { } r) field.Constant = r;
            }
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode == OpCodes.Ldstr && instruction.Operand is string s && Replace(type, method.FullName, s) is { } r) instruction.Operand = r;
                }
            }
        }
        return changed;
    }

    private static IEnumerable<(TypeDefinition Type, string Where, string Value)> Literals(AssemblyDefinition assembly)
    {
        foreach (var type in assembly.MainModule.GetTypes())
        {
            foreach (var field in type.Fields)
                if (field.HasConstant && field.Constant is string s) yield return (type, field.FullName, s);
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var instruction in method.Body.Instructions)
                    if (instruction.OpCode == OpCodes.Ldstr && instruction.Operand is string s) yield return (type, method.FullName, s);
            }
        }
    }

    private static string Shorten(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    private static string ManagedDir(string clientDir)
    {
        var managed = Path.Combine(clientDir, "ro3_Data", "Managed");
        if (!File.Exists(Path.Combine(clientDir, "ro3.exe")) || !Directory.Exists(managed))
            throw new DirectoryNotFoundException($"{clientDir} is not an RO3 client folder (expected ro3.exe and ro3_Data\\Managed)");
        return managed;
    }

    private static string BackupDir(string clientDir) => Path.Combine(clientDir, "ro3emu-backup");
}
