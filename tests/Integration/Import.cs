using System.IO.Compression;
using System.Text.Json;
using Cosmoteer.Mods;
using Halfling;
using Halfling.IO;
using Halfling.ObjectText;
using Halfling.Serialization.ObjectText;
using ModDeck;

internal static partial class Test
{
    private static async Task CheckLocalImport(string scratch)
    {
        App.Setters.ObjectTextSerializer = new ObjectTextSerializer();
        string area = Directory.CreateDirectory(Path.Combine(scratch, "local-import-" + Guid.NewGuid().ToString("N"))).FullName;
        string archives = Directory.CreateDirectory(Path.Combine(area, "archives")).FullName;
        string mods = Path.Combine(area, "Mods");
        string source = Path.Combine(archives, "sample.ZIP");
        string target = Path.Combine(mods, "sample");
        const string rules = "ID = test.local.import\nName = \"隔离导入\"\nVersion = \"1.0\"\n";

        void Archive(string path, string manifest, params (string Name, string Text, int Attributes)[] entries)
        {
            using var file = File.Create(path);
            using var zip = new ZipArchive(file, ZipArchiveMode.Create);
            void Add(string name, string text, int attributes)
            {
                var entry = zip.CreateEntry(name);
                entry.ExternalAttributes = attributes;
                using var writer = new StreamWriter(entry.Open());
                writer.Write(text);
            }
            Add("mod.rules", manifest, 0);
            foreach (var entry in entries) Add(entry.Name, entry.Text, entry.Attributes);
        }

        ModInfo Native(string folder)
        {
            var errors = new List<(string ModID, string Error)>();
            if (ModInfo.TryLoadMod(folder, ModInstallSource.User, null, false, out var info, errors)) return info;
            throw new InvalidDataException("Invalid import fixture: " + string.Join("\n", errors.Select(e => e.Error)));
        }

        // Include empty directories as well as bytes, so leaked staging trees are visible.
        string Tree() => string.Join("\n", Directory.EnumerateFileSystemEntries(area, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(area, path) +
                (Directory.Exists(path) ? "/" : ":" + Convert.ToHexString(File.ReadAllBytes(path)))));

        async Task Reject<T>(Func<Task> action, string name) where T : Exception
        {
            try { await action(); }
            catch (T) { Check(true, name); return; }
            throw new Exception("Exception expected: " + name);
        }

        Check(LocalImport.Destination(source, mods) == target && !Directory.Exists(mods),
            "ZIP destination is a direct child of the isolated Mods directory and preflight creates nothing");
        foreach (string name in new[] { ".zip", "..zip", "...zip", "bad..zip", "bad .zip", "bad:stream.zip", "sample.7z" })
            Expect<InvalidDataException>(() => LocalImport.Destination(Path.Combine(archives, name), mods),
                "reject invalid import filename " + name);
        Check(!Directory.Exists(mods), "invalid destination checks do not create the Mods directory");

        Archive(source, rules, ("payload.txt", "first install", 0), ("data/original.rules", "original data", 0));
        string? staged = null;
        int validations = 0;
        string installed = await LocalImport.InstallAsync(source, mods, false, folder =>
        {
            staged = folder;
            validations++;
            Check(!Directory.Exists(target) && Path.GetDirectoryName(Path.GetDirectoryName(folder)) == area &&
                Path.GetDirectoryName(folder) != mods && File.ReadAllText(Path.Combine(folder, "payload.txt")) == "first install",
                "validate receives extracted files in an independent workspace beside Mods before publication");
            Check(Native(folder).ID == "test.local.import", "native manifest reader accepts the staged ZIP");
        });
        Check(installed == target && validations == 1 && Native(target).ID == "test.local.import" &&
            File.ReadAllText(Path.Combine(target, "data/original.rules")) == "original data" && !Directory.Exists(staged),
            "valid ZIP installs at the reported destination and removes its staging directory");
        Check(Directory.GetFileSystemEntries(area).Length == 2, "first import leaves only archives and Mods beside the destination");

        string oldOnly = Path.Combine(target, "old-only.txt");
        File.WriteAllText(oldOnly, "keep until validated");
        Archive(source, rules, ("payload.txt", "replacement", 0), ("data/new.rules", "replacement data", 0));
        string before = Tree();
        // A declined overwrite prompt ends after Destination; InstallAsync has no dialog/cancellation API.
        Check(LocalImport.Destination(source, mods) == target && Tree() == before,
            "preflight before declining overwrite leaves the existing directory and archive untouched");
        await Reject<IOException>(() => LocalImport.InstallAsync(source, mods, false, _ => validations++),
            "an existing destination requires explicit overwrite authorization");
        Check(validations == 1 && Tree() == before, "unauthorized overwrite does not validate, change files or leave temporary directories");
        Expect<IOException>(() => LocalImport.Destination(source, source), "a regular file cannot be used as the Mods directory");
        string blocked = Path.Combine(mods, "blocked");
        File.WriteAllText(blocked, "not a directory");
        before = Tree();
        Expect<IOException>(() => LocalImport.Destination(Path.Combine(archives, "blocked.zip"), mods),
            "a regular file cannot be used as an import destination");
        Check(Tree() == before, "destination collision checks leave files intact");
        File.Delete(blocked);

        Archive(source, "ID = [", ("payload.txt", "invalid replacement", 0));
        before = Tree();
        await Reject<InvalidDataException>(() => LocalImport.InstallAsync(source, mods, true, folder =>
        {
            validations++;
            Check(File.ReadAllText(oldOnly) == "keep until validated" &&
                File.ReadAllText(Path.Combine(target, "payload.txt")) == "first install",
                "the old install is still present while the native validator rejects a corrupt manifest");
            _ = Native(folder);
        }), "corrupt native manifest aborts an authorized replacement");
        Check(validations == 2 && Tree() == before, "invalid manifest preserves every old file and cleans the staging workspace");

        string absolute = Path.GetFullPath(Path.Combine(area, "absolute-entry.txt")).Replace('\\', '/');
        string rooted = "/" + Path.GetRelativePath(Path.GetPathRoot(area)!, Path.Combine(area, "rooted-entry.txt")).Replace('\\', '/');
        foreach (var entry in new (string Name, int Attributes)[]
        {
            ("../escape.txt", 0),
            (@"..\escape.txt", 0),
            (absolute, 0),
            (rooted, 0),
            ("payload.txt:metadata", 0),
            ("link", unchecked((int)0xA1FF0000)), // Unix symlink, independent of Windows symlink privileges.
            ("reparse", (int)FileAttributes.ReparsePoint),
            ("trailing./payload.txt", 0)
        })
        {
            Archive(source, rules, ("payload.txt", "unsafe replacement", 0), (entry.Name, "../escape.txt", entry.Attributes));
            before = Tree();
            int priorValidations = validations;
            await Reject<InvalidDataException>(() => LocalImport.InstallAsync(source, mods, true, _ => validations++),
                "reject unsafe ZIP entry " + entry.Name);
            Check(validations == priorValidations && Tree() == before,
                "unsafe ZIP does not reach validation, alter the old install, escape staging or leak temporary files");
        }

        Archive(source, rules, ("payload.txt", "replacement", 0), ("data/new.rules", "replacement data", 0));
        before = Tree();
        await Reject<OperationCanceledException>(() => LocalImport.InstallAsync(source, mods, true,
            _ => throw new OperationCanceledException("validation cancelled")), "cancelled validation aborts replacement");
        Check(Tree() == before, "cancelled validation preserves the old install and removes temporary files");

        string arrivingArchive = Path.Combine(archives, "arriving.zip");
        string arriving = Path.Combine(mods, "arriving");
        Archive(arrivingArchive, rules, ("payload.txt", "incoming", 0));
        before = Tree();
        await Reject<IOException>(() => LocalImport.InstallAsync(arrivingArchive, mods, false, folder =>
        {
            staged = folder;
            _ = Native(folder);
            Directory.CreateDirectory(arriving);
            File.WriteAllText(Path.Combine(arriving, "owner.txt"), "another installer won");
        }), "a target created during validation still requires overwrite authorization");
        Check(File.ReadAllText(Path.Combine(arriving, "owner.txt")) == "another installer won" &&
            Directory.GetFileSystemEntries(arriving).Length == 1 && !Directory.Exists(staged),
            "a racing destination is preserved without merging incoming files into it");
        Directory.Delete(arriving, true);
        Check(Tree() == before, "apart from the simulated competing install, the race leaves no changes or temporary directories");

        installed = await LocalImport.InstallAsync(source, mods, true, folder =>
        {
            staged = folder;
            Check(File.Exists(oldOnly) && File.ReadAllText(Path.Combine(target, "payload.txt")) == "first install",
                "successful overwrite also validates before moving the old directory");
            _ = Native(folder);
        });
        Check(installed == target && Native(target).ID == "test.local.import" &&
            File.ReadAllText(Path.Combine(target, "payload.txt")) == "replacement" &&
            File.ReadAllText(Path.Combine(target, "data/new.rules")) == "replacement data" &&
            !File.Exists(oldOnly) && !File.Exists(Path.Combine(target, "data/original.rules")),
            "authorized replacement publishes the new files and removes files unique to the old install");
        Check(!Directory.Exists(staged) && Directory.GetFileSystemEntries(area).Length == 2 &&
            Directory.GetDirectories(mods).SequenceEqual(new[] { target }),
            "successful replacement removes staging and backup directories");

        // Single top-level wrapped folder ZIP (e.g. WrappedMod/mod.rules + WrappedMod/moddeck.json) unwraps cleanly.
        string wrappedZip = Path.Combine(archives, "WrappedMod.zip");
        string wrappedTarget = Path.Combine(mods, "WrappedMod");
        using (var file = File.Create(wrappedZip))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            void AddWrapped(string name, string text)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(text);
            }
            AddWrapped("WrappedMod/mod.rules", "ID = test.local.wrapped\nName = \"Wrapped\"\nVersion = \"1.0\"\n");
            AddWrapped("WrappedMod/moddeck.json", """{"name":{"zh-cn":"嵌套包导入"}}""");
            AddWrapped("WrappedMod/WrappedMod/nested.txt", "same-name child survives unwrap");
        }
        string wrappedInstalled = await LocalImport.InstallAsync(wrappedZip, mods, false, folder =>
        {
            Check(File.Exists(Path.Combine(folder, "mod.rules")) && File.Exists(Path.Combine(folder, "moddeck.json")),
                "single-root-folder ZIP is unwrapped before validation so mod.rules and moddeck.json sit at mod root");
            Check(Native(folder).ID == "test.local.wrapped", "native manifest reader accepts unwrapped archive");
        });
        Check(wrappedInstalled == wrappedTarget &&
            Options.ReadManifest(wrappedTarget).Name?.Resolve() == "嵌套包导入" &&
            File.ReadAllText(Path.Combine(wrappedTarget, "WrappedMod", "nested.txt")) == "same-name child survives unwrap",
            "unwrapped archive exposes moddeck.json at mod root and preserves same-name child directories");

        // 1.3.0: macOS Finder ZIP with __MACOSX and .DS_Store unwraps cleanly and strips metadata
        string macZip = Path.Combine(archives, "MacMod.zip");
        string macTarget = Path.Combine(mods, "MacMod");
        using (var file = File.Create(macZip))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            void AddMac(string name, string text)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(text);
            }
            AddMac("__MACOSX/MacMod/._mod.rules", "appledouble");
            AddMac(".DS_Store", "finder");
            AddMac("MacMod/.DS_Store", "finder-inner");
            AddMac("MacMod/mod.rules", "ID = test.local.macos\nName = \"Mac Wrapped\"\nVersion = \"1.0\"\n");
        }
        string macInstalled = await LocalImport.InstallAsync(macZip, mods, false, folder =>
        {
            Check(File.Exists(Path.Combine(folder, "mod.rules")) &&
                !Directory.Exists(Path.Combine(folder, "__MACOSX")) &&
                !File.Exists(Path.Combine(folder, ".DS_Store")),
                "macOS __MACOSX and .DS_Store entries are stripped before unwrapping single wrapper folder");
            Check(Native(folder).ID == "test.local.macos", "native manifest reader accepts cleaned macOS archive");
        });
        Check(macInstalled == macTarget, "cleaned macOS archive installs cleanly at expected target");

        // 1.3.0: Reject ZIP exceeding MaxArchiveEntries bound
        string bombZip = Path.Combine(archives, "TooManyEntries.zip");
        using (var file = File.Create(bombZip))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            for (int i = 0; i <= LocalImport.MaxArchiveEntries; i++)
                zip.CreateEntry($"f{i}.txt");
        }
        await Reject<InvalidDataException>(() => LocalImport.InstallAsync(bombZip, mods, false, _ => { }),
            "ZIP exceeding MaxArchiveEntries is rejected before extraction completes");

        // Wave 1-B: Reserved Windows device names in ZIP filename and archive entries + empty path segments
        foreach (string reserved in new[] { "CON.zip", "NUL.zip", "COM1.zip", "LPT9.zip", "aux.extra.zip" })
            Expect<InvalidDataException>(() => LocalImport.Destination(Path.Combine(archives, reserved), mods),
                "reject Windows reserved device name in ZIP filename " + reserved);

        foreach (string unsafeName in new[] { "sub/NUL.txt", "CON", "dir/COM1.rules", "a//b.txt", "empty-dir//" })
        {
            string badZip = Path.Combine(archives, "unsafe-entry.zip");
            Archive(badZip, rules, (unsafeName, "bad", 0));
            before = Tree();
            await Reject<InvalidDataException>(() => LocalImport.InstallAsync(badZip, mods, false, _ => { }),
                "reject unsafe/reserved/empty-segment ZIP entry " + unsafeName);
            Check(Tree() == before, "unsafe entry rejection leaves directory tree clean: " + unsafeName);
        }

        // Wave 1-B: Case-insensitive duplicate entries and file/directory collisions
        string dupZip = Path.Combine(archives, "CaseCollision.zip");
        using (var file = File.Create(dupZip))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            void AddRaw(string name, string text)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open());
                w.Write(text);
            }
            AddRaw("mod.rules", rules);
            AddRaw("Data/a.txt", "one");
            AddRaw("data/A.txt", "two");
        }
        before = Tree();
        try
        {
            await LocalImport.InstallAsync(dupZip, mods, false, _ => { });
            throw new Exception("Expected duplicate-entry rejection for case-colliding ZIP");
        }
        catch (InvalidDataException ex)
        {
            Check(ex.Message == L10n.T("error.import.duplicate-entry") && Tree() == before,
                "case-insensitive duplicate ZIP entries are rejected with localized error and clean workspace");
        }

        string fileDirZip = Path.Combine(archives, "FileDirCollision.zip");
        using (var file = File.Create(fileDirZip))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            void AddRaw(string name, string text)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open());
                w.Write(text);
            }
            AddRaw("mod.rules", rules);
            AddRaw("shared", "file");
            AddRaw("SHARED/nested.txt", "child");
        }
        before = Tree();
        await Reject<InvalidDataException>(() => LocalImport.InstallAsync(fileDirZip, mods, false, _ => { }),
            "file-vs-directory case collision inside ZIP is rejected cleanly");
        Check(Tree() == before, "file-vs-directory collision leaves zero workspace residue");

        // Wave 1-B: Overflow-safe declared size check + bounded actual byte streaming + spoofed CD CRC-32 defense
        Expect<InvalidDataException>(() => LocalImport.AddDeclaredLength(100, long.MaxValue, 1L << 30),
            "AddDeclaredLength rejects long-overflow wraparound");
        Expect<InvalidDataException>(() => LocalImport.AddDeclaredLength(0, -1, 1L << 30),
            "AddDeclaredLength rejects negative entry length");

        using (var bigSrc = new MemoryStream(new byte[4096]))
        using (var sink = new MemoryStream())
        {
            Expect<InvalidDataException>(() => LocalImport.CopyBounded(bigSrc, sink, new byte[512], 1024, CancellationToken.None, out _),
                "CopyBounded aborts streaming copy when actual decompressed bytes exceed remaining budget");
        }

        string oversizedZip = Path.Combine(archives, "OversizedPayload.zip");
        using (var file = File.Create(oversizedZip))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("mod.rules").Open())) w.Write(rules);
            var big = zip.CreateEntry("big.bin", CompressionLevel.SmallestSize);
            using (var s = big.Open()) s.Write(new byte[8192]);
        }
        before = Tree();
        try
        {
            await LocalImport.InstallAsync(oversizedZip, mods, false, _ => { }, maxUncompressedBytes: 1024);
            throw new Exception("Expected oversized archive rejection");
        }
        catch (InvalidDataException ex)
        {
            Check(ex.Message == L10n.T("error.import.archive-too-large") && Tree() == before,
                "archive exceeding uncompressed byte budget is rejected and workspace is cleaned");
        }

        // Spoof Central Directory uncompressed_size down to 16 bytes (.NET 10 truncates DeflateStream at CD length -> caught by CRC-32).
        string spoofZip = Path.Combine(archives, "SpoofedBomb.zip");
        File.Copy(oversizedZip, spoofZip, overwrite: true);
        byte[] zipBytes = File.ReadAllBytes(spoofZip);
        bool patchedCd = false;
        byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes("big.bin");
        for (int i = 0; i <= zipBytes.Length - 46 - nameBytes.Length; i++)
        {
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x01 && zipBytes[i + 3] == 0x02 &&
                BitConverter.ToUInt16(zipBytes, i + 28) == nameBytes.Length &&
                zipBytes.AsSpan(i + 46, nameBytes.Length).SequenceEqual(nameBytes))
            {
                BitConverter.GetBytes(16u).CopyTo(zipBytes, i + 24);
                patchedCd = true;
                break;
            }
        }
        Check(patchedCd, "crafted spoofed-CD fixture patched Central Directory uncompressed_size");
        File.WriteAllBytes(spoofZip, zipBytes);
        using (var verifyZip = ZipFile.OpenRead(spoofZip))
            Check(verifyZip.GetEntry("big.bin")!.Length == 16, "spoofed ZIP entry reports forged 16-byte header length");
        before = Tree();
        try
        {
            await LocalImport.InstallAsync(spoofZip, mods, false, _ => { }, maxUncompressedBytes: 1024);
            throw new Exception("Expected spoofed-CD CRC-32 rejection");
        }
        catch (InvalidDataException ex)
        {
            Check(ex.Message == L10n.T("error.import.unsafe-entry") && Tree() == before,
                "forged Central Directory truncation is caught by CRC-32 verification and cleans workspace");
        }

        // Wave 1-B: Mid-import CancellationToken aborts cleanly without touching existing install
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            before = Tree();
            await Reject<OperationCanceledException>(() => LocalImport.InstallAsync(source, mods, true, _ => { }, cts.Token),
                "cancelled CancellationToken aborts InstallAsync cleanly");
            Check(Tree() == before, "cancelled InstallAsync preserves existing target and leaks no staging directories");
        }

        // Wave 1-B: Target-in-use overwrite produces localized actionable IOException and preserves target
        before = Tree();
        using (var lockStream = new FileStream(Path.Combine(target, "payload.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                await LocalImport.InstallAsync(source, mods, true, folder => _ = Native(folder));
                throw new Exception("Expected target-in-use IOException when overwriting locked mod directory");
            }
            catch (IOException ex)
            {
                Check(ex.Message == L10n.T("error.import.target-in-use", Path.GetFileName(target)),
                    "overwriting locked mod directory reports localized target-in-use guidance");
            }
        }
        Check(Tree() == before, "failed locked-target overwrite preserves original mod files and cleans workspace");

        // Wave 1-B: Stale orphan .moddeck-import-* workspaces (>1h old) are cleaned while fresh ones stay intact
        string staleOrphan = Directory.CreateDirectory(Path.Combine(area, LocalImport.ImportWorkspacePrefix + "stale")).FullName;
        File.WriteAllText(Path.Combine(staleOrphan, "leftover.tmp"), "old");
        Directory.SetLastWriteTimeUtc(staleOrphan, DateTime.UtcNow.AddHours(-2));
        string freshOrphan = Directory.CreateDirectory(Path.Combine(area, LocalImport.ImportWorkspacePrefix + "fresh")).FullName;
        File.WriteAllText(Path.Combine(freshOrphan, "active.tmp"), "new");
        Directory.SetLastWriteTimeUtc(freshOrphan, DateTime.UtcNow);
        await LocalImport.InstallAsync(source, mods, true, folder => _ = Native(folder));
        Check(!Directory.Exists(staleOrphan) && Directory.Exists(freshOrphan),
            "import removes stale orphan .moddeck-import-* workspaces while leaving fresh workspaces untouched");
        Directory.Delete(freshOrphan, recursive: true);
    }

    private static async Task CheckImportedDraft(string project, string scratch)
    {
        string area = Directory.CreateDirectory(Path.Combine(scratch, "import-draft-" + Guid.NewGuid().ToString("N"))).FullName;
        string root = Path.Combine(area, "state");
        const string schema = """
            {"options":[
              {"key":"amount","kind":"number","min":0,"max":10,"step":1,"default":1},
              {"key":"label","kind":"text","default":"original label"}
            ]}
            """;

        ModInfo Fixture(string folder, string id, string? workshop = null)
        {
            string dir = Directory.CreateDirectory(Path.Combine(area, workshop == null ? "Mods" : "Workshop", folder)).FullName;
            string manifest = Path.Combine(dir, "mod.rules");
            if (id == Entry.Id)
            {
                File.Copy(Path.Combine(project, "mod.rules"), manifest);
                File.Copy(Path.Combine(project, "examples", "moddeck.json"), Path.Combine(dir, "moddeck.json"));
            }
            else
            {
                File.WriteAllText(manifest, $"ID = {id}\nName = \"隔离草稿 {folder}\"\nVersion = \"1.0\"\n");
                File.WriteAllText(Path.Combine(dir, "moddeck.json"), schema);
                // Library.Scan reads PE metadata and hashes; the copied assembly is never loaded or executed.
                File.Copy(typeof(Test).Assembly.Location, Path.Combine(dir, "fixture.dll"));
            }
            var reader = new ObjectTextSerializer().CreateGenericSerialReader(new OTFile(manifest));
            return new ModInfo(new AbsolutePath(dir), workshop == null ? ModInstallSource.User : ModInstallSource.Workshop,
                workshop, reader, false);
        }

        var ownInfo = Fixture("manager", Entry.Id);
        var mainInfo = Fixture("original", "test.import.draft");
        var offInfo = Fixture("disabled", "test.import.disabled");
        var own = new Mod(ownInfo, root, true, true);
        var main = new Mod(mainInfo, root, false, true);
        var off = new Mod(offInfo, root, true, true);
        var previous = new Deck(root, [own, main, off], [own.Folder, off.Folder]);
        previous.Toggle(main, true);
        previous.Toggle(off, false);
        main.Set(main.Specs.Single(s => s.Key == "amount"), "7");
        off.Set(off.Specs.Single(s => s.Key == "amount"), "8");
        own.Set(own.Specs.Single(s => s.Key == "compact"), "true");
        int confirmations = 0;
        await own.ToggleAutoTrust(() => { confirmations++; return Task.FromResult(true); });
        main.IntroExpanded = true;
        main.ConfigExpanded = false;
        off.IntroExpanded = false;
        off.ConfigExpanded = false;
        own.IntroExpanded = true;
        own.ConfigExpanded = true;
        var approved = main.Libraries.Single();
        previous.Approved.Add(approved);
        // Exercise the On guard even if a stale approval remains for a disabled entry.
        previous.Approved.Add(off.Libraries.Single());
        previous.Store.Save(previous.Snapshot("导入草稿"), false);
        previous.ReloadProfiles();
        previous.Active = "导入草稿";

        string DraftState() => JsonSerializer.Serialize(new
        {
            previous.Active,
            Initial = previous.Initial.Select(p => p.ToString()).Order(StringComparer.Ordinal),
            All = previous.All.Select(m => new
            {
                m.Id, Folder = m.Folder.ToString(), m.On, m.WasOn, m.Values, m.Original,
                m.IntroExpanded, m.ConfigExpanded
            }),
            Approved = previous.Approved.OrderBy(lib => lib.Path, StringComparer.Ordinal)
        });
        string oldDraft = DraftState();
        Options.Write(root, main.Id, new() { ["amount"] = "2", ["label"] = "fresh committed label" });
        Options.Write(root, off.Id, new() { ["amount"] = "3", ["label"] = "fresh disabled label" });
        var otherInfo = Fixture("new-copy", main.Id, "1234567890");
        ModInfo[] infos = [ownInfo, mainInfo, offInfo, otherInfo];
        HashSet<AbsolutePath> initial = [ownInfo.Folder, mainInfo.Folder];
        Deck Scan() => new(root, infos.Select(info => new Mod(info, root, initial.Contains(info.Folder), true)), new(initial));
        Mod At(Deck deck, ModInfo info) => deck.All.Single(m => m.Folder.Equals(info.Folder));

        var selectionRefresh = new Deck(root,
            infos.Select(info => new Mod(info, root, previous.Initial.Contains(info.Folder), true)), new(previous.Initial));
        selectionRefresh.PreserveDraft(previous);
        Check(At(selectionRefresh, mainInfo).On && !At(selectionRefresh, offInfo).On &&
            selectionRefresh.Added == 1 && selectionRefresh.Removed == 1,
            "both pending enable and pending disable survive a refresh with the original enabled paths");

        var refreshed = Scan();
        refreshed.PreserveDraft(previous);
        var current = At(refreshed, mainInfo);
        var currentOff = At(refreshed, offInfo);
        var currentOwn = At(refreshed, ownInfo);
        var other = At(refreshed, otherInfo);
        Check(current.On && !currentOff.On && current.WasOn && !main.WasOn && !currentOff.WasOn && off.WasOn &&
            refreshed.Initial.SetEquals(initial), "import refresh carries selection while retaining the new scan's enabled baseline");
        Check(current.Values["amount"] == "7" && current.Original["amount"] == "2" &&
            current.Values["label"] == "fresh committed label" && current.Original["label"] == "fresh committed label",
            "only edited option values migrate over fresh committed values and defaults");
        Check(currentOff.Values["amount"] == "8" && currentOff.Original["amount"] == "3" &&
            currentOff.Values["label"] == "fresh disabled label", "unchecked mods retain their draft configuration over the new baseline");
        Check(current.IntroExpanded && !current.ConfigExpanded && !currentOff.IntroExpanded && !currentOff.ConfigExpanded &&
            currentOwn.IntroExpanded && currentOwn.ConfigExpanded, "intro and configuration folds migrate independently for each source");
        Check(refreshed.Compact && refreshed.AutoTrust && confirmations == 1 &&
            currentOwn.Original["compact"] == "false" && currentOwn.Original[Mod.AutoTrustKey] == "false",
            "confirmed local auto-trust and ordinary manager edits survive without changing their committed baseline");
        Check(refreshed.Approved.SetEquals([current.Libraries.Single()]) && current.Libraries.Single() == approved &&
            !refreshed.Approved.Contains(currentOff.Libraries.Single()),
            "only an unchanged library of a still-selected mod retains approval");
        Check(!other.On && !other.WasOn && other.Values["amount"] == other.Original["amount"] &&
            !other.IntroExpanded && other.ConfigExpanded && !refreshed.Approved.Contains(other.Libraries.Single()),
            "a newly imported source with the same ID inherits neither selection, edits, folds nor approval");
        Check(refreshed.Active == previous.Active && DraftState() == oldDraft,
            "an existing active preset survives and successful merging leaves the previous draft untouched");

        var withoutPreset = Scan();
        withoutPreset.Profiles.Clear();
        withoutPreset.PreserveDraft(previous);
        Check(withoutPreset.Active == null, "refresh clears an active preset that no longer exists");

        string dll = approved.Path;
        byte[] bytes = File.ReadAllBytes(dll);
        try
        {
            File.WriteAllBytes(dll, [.. bytes, 0]);
            var changed = Scan();
            var changedLibrary = At(changed, mainInfo).Libraries.Single();
            Check(changedLibrary.Path == approved.Path && changedLibrary.Id == approved.Id && changedLibrary.Digest != approved.Digest,
                "changed-content fixture retains its path and MVID while changing its digest");
            changed.PreserveDraft(previous);
            Check(changed.Approved.Count == 0 && At(changed, mainInfo).On && At(changed, mainInfo).Values["amount"] == "7" &&
                DraftState() == oldDraft, "changed DLL bytes revoke approval while retaining selection and configuration drafts");
        }
        finally { File.WriteAllBytes(dll, bytes); }

        string renamed = Path.Combine(Path.GetDirectoryName(dll)!, "renamed.dll");
        File.Move(dll, renamed);
        try
        {
            var moved = Scan();
            var movedLibrary = At(moved, mainInfo).Libraries.Single();
            Check(movedLibrary.Path != approved.Path && movedLibrary.Id == approved.Id && movedLibrary.Digest == approved.Digest,
                "renamed-library fixture retains identical metadata and content at a different path");
            moved.PreserveDraft(previous);
            Check(moved.Approved.Count == 0 && DraftState() == oldDraft, "moving an otherwise identical DLL also revokes draft approval");
        }
        finally { File.Move(renamed, dll); }

        string schemaFile = Path.Combine(mainInfo.Folder.ToString(), "moddeck.json");
        try
        {
            foreach (var conflict in new (string Name, string Schema)[]
            {
                ("removed option", """{"options":[]}"""),
                ("changed option kind", """{"options":[{"key":"amount","kind":"text","default":"1"}]}"""),
                ("narrowed numeric range", """{"options":[{"key":"amount","kind":"number","min":0,"max":5,"step":1,"default":1}]}"""),
                ("changed numeric step", """{"options":[{"key":"amount","kind":"number","min":0,"max":10,"step":2,"default":0}]}""")
            })
            {
                File.WriteAllText(schemaFile, conflict.Schema);
                var incompatible = Scan();
                Check(At(incompatible, mainInfo).Problem == null, "replacement schema itself is valid: " + conflict.Name);
                Expect<InvalidDataException>(() => incompatible.PreserveDraft(previous), "reject draft migration after " + conflict.Name);
                Check(DraftState() == oldDraft, "schema conflict preserves all previous values, selection, folds, consent, approval and active preset");
            }
        }
        finally { File.WriteAllText(schemaFile, schema); }

        var replacedSource = Scan();
        replacedSource.All.RemoveAll(m => m.Folder.Equals(mainInfo.Folder));
        Expect<InvalidDataException>(() => replacedSource.PreserveDraft(previous),
            "a same-ID alternative cannot replace a missing source with pending edits and approval");
        Check(DraftState() == oldDraft, "source conflict leaves the previous draft available for recovery");

        Options.Write(root, Entry.Id, new() { ["compact"] = "false", [Mod.AutoTrustKey] = "true" });
        var savedOwn = new Mod(ownInfo, root, true, true);
        var savedConsent = new Deck(root, [savedOwn], [savedOwn.Folder]);
        Options.Write(root, Entry.Id, new() { ["compact"] = "false", [Mod.AutoTrustKey] = "false" });
        var freshOwn = new Mod(ownInfo, root, true, true);
        var freshConsent = new Deck(root, [freshOwn], [freshOwn.Folder]);
        freshConsent.PreserveDraft(savedConsent);
        Check(savedOwn.Original[Mod.AutoTrustKey] == "true" && !savedOwn.Edited && freshConsent.AutoTrust &&
            freshOwn.Original[Mod.AutoTrustKey] == "false", "previously committed local consent survives even without a pending option edit");
        await savedOwn.ToggleAutoTrust(() => throw new Exception("disabling auto-trust must not request consent"));
        Options.Write(root, Entry.Id, new() { ["compact"] = "false", [Mod.AutoTrustKey] = "true" });
        var optOutOwn = new Mod(ownInfo, root, true, true);
        var optOut = new Deck(root, [optOutOwn], [optOutOwn.Folder]);
        optOut.PreserveDraft(savedConsent);
        Check(!optOut.AutoTrust && optOutOwn.Original[Mod.AutoTrustKey] == "true" && !savedConsent.AutoTrust,
            "a pending local opt-out survives a refresh whose committed baseline still enables auto-trust");

        current.Set(current.Specs.Single(s => s.Key == "amount"), "6");
        currentOff.Set(currentOff.Specs.Single(s => s.Key == "amount"), "4");
        current.IntroExpanded = false;
        refreshed.Approved.Clear();
        Check(DraftState() == oldDraft && current.Original["amount"] == "2" && currentOff.Original["amount"] == "3",
            "editing the refreshed window cannot mutate the old draft or either new committed option baseline");
    }
}
