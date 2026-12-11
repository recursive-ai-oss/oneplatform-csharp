using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

// Build step of RecursiveAI.OnePlatform.Firebase: fetches the pinned Firebase Messaging libraries, checks their hashes, turns them into dex files,
// compiled resources and a merged manifest with the Android SDK's own tools (d8, aapt2) and, when the glue is built from source, javac.
public class OnePlatformFirebasePrepare : Task
{
    [Required] public ITaskItem[] Libraries { get; set; }
    [Required] public string CacheDir { get; set; }
    [Required] public string OutDir { get; set; }
    [Required] public string AndroidHome { get; set; }
    public string ApplicationId { get; set; }
    public string BaseManifest { get; set; }
    public string GlueDex { get; set; }
    public string GlueManifest { get; set; }
    public ITaskItem[] GlueSources { get; set; }
    public string GlueSourcePath { get; set; }
    public string GlueOutput { get; set; }
    public bool DexClosure { get; set; }
    [Output] public ITaskItem[] DexFiles { get; set; }
    [Output] public ITaskItem[] ResourceFiles { get; set; }
    [Output] public string MergedManifest { get; set; }
    [Output] public string ResourcePackages { get; set; }

    private static readonly XNamespace A = "http://schemas.android.com/apk/res/android";
    private static readonly XNamespace Tools = "http://schemas.android.com/tools";

    public override bool Execute()
    {
        try
        {
            Run();
            return !Log.HasLoggedErrors;
        }
        catch (Exception e)
        {
            Log.LogError("Firebase Messaging build step failed: " + e.Message);
            return false;
        }
    }

    private void Run()
    {
        if (string.IsNullOrEmpty(AndroidHome) || !Directory.Exists(AndroidHome))
        {
            throw new InvalidOperationException("the Android SDK was not found; set ANDROID_HOME (or OnePlatformAndroidHome) to the SDK folder");
        }

        var buildTools = Directory.GetDirectories(Path.Combine(AndroidHome, "build-tools")).OrderBy(d => ParseVersion(Path.GetFileName(d))).LastOrDefault()
            ?? throw new InvalidOperationException("no build-tools under " + AndroidHome);
        var platform = Directory.GetDirectories(Path.Combine(AndroidHome, "platforms")).Where(d => File.Exists(Path.Combine(d, "android.jar")))
            .OrderBy(d => ParseVersion(Path.GetFileName(d))).LastOrDefault() ?? throw new InvalidOperationException("no platform under " + AndroidHome);
        var androidJar = Path.Combine(platform, "android.jar");
        var win = Path.DirectorySeparatorChar == '\\';
        var d8 = Path.Combine(buildTools, win ? "d8.bat" : "d8");
        var aapt2 = Path.Combine(buildTools, win ? "aapt2.exe" : "aapt2");

        Directory.CreateDirectory(OutDir);
        var extracted = Path.Combine(OutDir, "libs");
        var jars = new List<string>();
        var manifests = new List<(string Package, string Path)>();
        var resDirs = new List<string>();
        var resPackages = new List<string>();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        foreach (var lib in Libraries)
        {
            var coords = lib.ItemSpec.Split(':');
            var version = lib.GetMetadata("Version");
            var ext = lib.GetMetadata("Packaging");
            var file = coords[1] + "-" + version + "." + ext;
            var local = Path.Combine(CacheDir, file);
            var want = lib.GetMetadata("Sha256");
            if (!File.Exists(local) || Hash(local) != want)
            {
                var url = lib.GetMetadata("Repository") + "/" + coords[0].Replace('.', '/') + "/" + coords[1] + "/" + version + "/" + file;
                Log.LogMessage(MessageImportance.High, "Fetching " + url);
                Directory.CreateDirectory(CacheDir);
                var bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                var tmp = local + ".part";
                File.WriteAllBytes(tmp, bytes);
                if (Hash(tmp) != want)
                {
                    File.Delete(tmp);
                    throw new InvalidOperationException(file + " from " + lib.GetMetadata("Repository") + " does not match the pinned SHA-256 " + want);
                }

                if (File.Exists(local))
                {
                    File.Delete(local);
                }

                File.Move(tmp, local);
            }

            if (ext == "jar")
            {
                jars.Add(local);
                continue;
            }

            var dir = Path.Combine(extracted, coords[1] + "-" + version);
            if (!Directory.Exists(dir))
            {
                ExtractSafely(local, dir + ".tmp");
                Directory.Move(dir + ".tmp", dir);
            }

            if (File.Exists(Path.Combine(dir, "classes.jar")))
            {
                jars.Add(Path.Combine(dir, "classes.jar"));
            }

            foreach (var extra in Directory.Exists(Path.Combine(dir, "libs")) ? Directory.GetFiles(Path.Combine(dir, "libs"), "*.jar") : new string[0])
            {
                jars.Add(extra);
            }

            if (File.Exists(Path.Combine(dir, "AndroidManifest.xml")))
            {
                manifests.Add((coords[0] + "." + coords[1], Path.Combine(dir, "AndroidManifest.xml")));
            }

            var res = Path.Combine(dir, "res");
            if (Directory.Exists(res) && Directory.EnumerateFiles(res, "*", SearchOption.AllDirectories).Any())
            {
                resDirs.Add(res);
                var package = File.Exists(Path.Combine(dir, "AndroidManifest.xml")) ? (string)XDocument.Load(Path.Combine(dir, "AndroidManifest.xml")).Root.Attribute("package") : null;
                if (!string.IsNullOrEmpty(package) && !resPackages.Contains(package))
                {
                    resPackages.Add(package);
                }
            }
        }

        var dexFiles = new List<ITaskItem>();
        string glueDex = GlueDex;
        if (GlueSources != null && GlueSources.Length > 0)
        {
            glueDex = BuildGlue(androidJar, d8, jars);
        }

        if (!DexClosure)
        {
            DexFiles = glueDex == null ? new ITaskItem[0] : new ITaskItem[] { new Microsoft.Build.Utilities.TaskItem(glueDex) };
            return;
        }

        // Libraries to dex files. d8 reads the platform jar only to resolve what the libraries call.
        var dexDir = Path.Combine(OutDir, "dex");
        var stamp = Path.Combine(dexDir, "stamp");
        var key = string.Join("\n", Libraries.Select(l => l.ItemSpec + l.GetMetadata("Version") + l.GetMetadata("Sha256"))) + buildTools;
        if (!File.Exists(stamp) || File.ReadAllText(stamp) != key)
        {
            if (Directory.Exists(dexDir))
            {
                Directory.Delete(dexDir, true);
            }

            Directory.CreateDirectory(dexDir);
            var args = new List<string> { "--release", "--min-api", "26", "--lib", androidJar, "--output", dexDir };
            args.AddRange(jars);
            Exec(d8, args, win);
            File.WriteAllText(stamp, key);
        }

        // The glue and the libraries are separate outputs; the packager numbers them classes.dex, classes2.dex, ... as it likes.
        foreach (var f in Directory.GetFiles(dexDir, "*.dex").OrderBy(f => f, StringComparer.Ordinal))
        {
            dexFiles.Add(new Microsoft.Build.Utilities.TaskItem(f));
        }

        if (glueDex != null)
        {
            dexFiles.Add(new Microsoft.Build.Utilities.TaskItem(glueDex));
        }

        DexFiles = dexFiles.ToArray();

        var resources = new List<ITaskItem>();
        var resOut = Path.Combine(OutDir, "res");
        Directory.CreateDirectory(resOut);
        for (var i = 0; i < resDirs.Count; i++)
        {
            var o = Path.Combine(resOut, i + "-" + new DirectoryInfo(Path.GetDirectoryName(resDirs[i])).Name + ".zip");
            Exec(aapt2, new List<string> { "compile", "--dir", resDirs[i], "-o", o }, win);
            resources.Add(new Microsoft.Build.Utilities.TaskItem(o));
        }

        ResourceFiles = resources.ToArray();
        ResourcePackages = string.Join(":", resPackages);

        if (!string.IsNullOrEmpty(ApplicationId))
        {
            MergedManifest = Path.Combine(OutDir, "AndroidManifest.xml");
            Merge(manifests);
        }
    }

    // The glue is this package's own Java: compiled against the libraries (and the platform's push receiver, from its source folder), and only
    // its own classes go into the dex.
    private string BuildGlue(string androidJar, string d8, List<string> jars)
    {
        var classes = Path.Combine(OutDir, "glue-classes");
        if (Directory.Exists(classes))
        {
            Directory.Delete(classes, true);
        }

        Directory.CreateDirectory(classes);
        var sep = Path.PathSeparator;
        var javac = new List<string> { "--release", "8", "-Xlint:-options", "-g:none", "-cp", androidJar + sep + string.Join(sep.ToString(), jars), "-d", classes };
        javac.AddRange(GlueSources.Select(s => s.ItemSpec));
        if (!string.IsNullOrEmpty(GlueSourcePath))
        {
            // The platform's own Java (the push receiver and the activity it talks to) is compiled too, so the glue can call it; it is not dexed here.
            javac.AddRange(Directory.GetFiles(GlueSourcePath, "*.java").OrderBy(f => f, StringComparer.Ordinal));
        }
        Exec("javac", javac, false);
        var own = Directory.GetFiles(classes, "OnePlatformFirebase*.class", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var outDir = Path.Combine(OutDir, "glue-dex");
        if (Directory.Exists(outDir))
        {
            Directory.Delete(outDir, true);
        }

        Directory.CreateDirectory(outDir);
        var args = new List<string> { "--release", "--min-api", "26", "--lib", androidJar, "--output", outDir };
        foreach (var j in jars)
        {
            args.Add("--classpath");
            args.Add(j);
        }

        args.Add("--classpath");
        args.Add(classes);
        args.AddRange(own);
        Exec(d8, args, Path.DirectorySeparatorChar == '\\');
        var target = string.IsNullOrEmpty(GlueOutput) ? Path.Combine(OutDir, "OnePlatformFirebase.dex") : GlueOutput;
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        File.Copy(Path.Combine(outDir, "classes.dex"), target, true);
        return target;
    }

    // Combines the libraries' manifests into the app's: permissions, queries and the application's components, each once, with the package
    // placeholder filled in and relative class names made whole. The app's own entries win. Attributes of the build-time "tools" namespace are dropped.
    private void Merge(List<(string Package, string Path)> manifests)
    {
        XDocument doc;
        if (!string.IsNullOrEmpty(BaseManifest))
        {
            doc = XDocument.Load(BaseManifest);
        }
        else
        {
            doc = new XDocument(new XElement("manifest", new XAttribute(XNamespace.Xmlns + "android", A.NamespaceName), new XAttribute("package", ApplicationId)));
        }

        var root = doc.Root;
        var app = root.Element("application");
        if (app == null)
        {
            app = new XElement("application");
            root.Add(app);
        }

        var seen = new HashSet<string>();
        foreach (var e in root.Elements().Concat(app.Elements()))
        {
            seen.Add(Identity(e));
        }

        var all = manifests.Select(m => m.Path).ToList();
        if (!string.IsNullOrEmpty(GlueManifest) && File.Exists(GlueManifest))
        {
            all.Add(GlueManifest);
        }

        foreach (var path in all)
        {
            var lib = XDocument.Load(path).Root;
            var package = (string)lib.Attribute("package") ?? "";
            foreach (var e in lib.Elements())
            {
                if (e.Name == "uses-permission" || e.Name == "uses-permission-sdk-23" || e.Name == "permission" || e.Name == "uses-feature")
                {
                    Add(root, e, package, seen);
                }
                else if (e.Name == "queries")
                {
                    var q = root.Element("queries");
                    if (q == null)
                    {
                        q = new XElement("queries");
                        root.Add(q);
                    }

                    foreach (var c in e.Elements())
                    {
                        Add(q, c, package, seen);
                    }
                }
                else if (e.Name == "application")
                {
                    foreach (var c in e.Elements())
                    {
                        Add(app, c, package, seen);
                    }
                }
            }
        }

        // The manifest element order Android expects does not matter to aapt2 beyond permissions before the application.
        var perms = root.Elements().Where(e => e.Name != "application").ToList();
        root.RemoveNodes();
        root.Add(perms);
        root.Add(app);
        doc.Save(MergedManifest);
    }

    private void Add(XElement into, XElement element, string package, HashSet<string> seen)
    {
        var copy = new XElement(element);
        foreach (var x in copy.DescendantsAndSelf())
        {
            x.Attributes().Where(a => a.Name.Namespace == Tools).Remove();
            foreach (var a in x.Attributes().ToList())
            {
                if (a.Value.Contains("${applicationId}"))
                {
                    a.Value = a.Value.Replace("${applicationId}", ApplicationId);
                }
            }

            var name = x.Attribute(A + "name");
            if (name != null && (x.Name.LocalName is "service" or "receiver" or "provider" or "activity" or "activity-alias") && package.Length > 0)
            {
                if (name.Value.StartsWith(".", StringComparison.Ordinal))
                {
                    name.Value = package + name.Value;
                }
                else if (!name.Value.Contains('.'))
                {
                    name.Value = package + "." + name.Value;
                }
            }
        }

        if (seen.Add(Identity(copy)))
        {
            into.Add(copy);
            return;
        }

        // The same component declared by several libraries (the component-discovery service lists each library's registrar as meta-data):
        // keep one element and gather what each one lists under it.
        var existing = into.Elements().FirstOrDefault(e => Identity(e) == Identity(copy));
        if (existing == null)
        {
            return;
        }

        foreach (var child in copy.Elements())
        {
            if (!existing.Elements().Any(e => Identity(e) == Identity(child)))
            {
                existing.Add(child);
            }
        }
    }

    private static string Identity(XElement e) => e.Name.LocalName + "|" + ((string)e.Attribute(A + "name") ?? e.ToString(SaveOptions.DisableFormatting));

    private void Exec(string file, List<string> args, bool viaCmd)
    {
        var psi = new ProcessStartInfo { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        // The task is compiled against netstandard2.0, which has no argument list: quote each argument by hand.
        var line = string.Join(" ", args.Select(a => "\"" + a.Replace("\"", "\\\"") + "\""));
        if (viaCmd)
        {
            psi.FileName = "cmd.exe";
            psi.Arguments = "/c \"\"" + file + "\" " + line + "\"";
        }
        else
        {
            psi.FileName = file;
            psi.Arguments = line;
        }

        var output = new StringBuilder();
        using var p = Process.Start(psi);
        p.OutputDataReceived += (s, e) => { if (e.Data != null) { lock (output) { output.AppendLine(e.Data); } } };
        p.ErrorDataReceived += (s, e) => { if (e.Data != null) { lock (output) { output.AppendLine(e.Data); } } };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException(Path.GetFileName(file) + " failed (" + p.ExitCode + "):\n" + output);
        }

        if (output.Length > 0)
        {
            Log.LogMessage(MessageImportance.Low, output.ToString());
        }
    }

    // The archives are Google's, but extraction still refuses a path that leaves the folder.
    private static void ExtractSafely(string archive, string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, true);
        }

        Directory.CreateDirectory(dir);
        var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
            if (!target.StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("an entry of " + Path.GetFileName(archive) + " names a path outside its folder");
            }

            if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            entry.ExtractToFile(target, true);
        }
    }

    private static string Hash(string path)
    {
        using (var s = File.OpenRead(path))
        using (var sha = SHA256.Create())
        {
            return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }
    }

    private static Version ParseVersion(string name)
    {
        var digits = new string(name.Where(c => char.IsDigit(c) || c == '.').ToArray());
        return Version.TryParse(digits, out var v) ? v : new Version(0, 0);
    }
}
