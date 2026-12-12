using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform;

// The activity's chooser for text, an address and files (opShareFiles in OnePlatformActivity). The answer comes through nativePicked.
public sealed unsafe partial class AndroidActivityHost
{
    private nint _shareFilesMethod;

    private void BindShareHook(nint cls) =>
        _shareFilesMethod = _mainJni.GetMethodId(cls, "opShareFiles", "(ILjava/lang/String;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;)V");

    /// <summary>Shows the chooser and waits for how it ended. App thread. Files go through the app's share provider, which the manifest must declare.</summary>
    internal Task<ShareResult> ShareAsync(ShareRequest request, CancellationToken cancellation)
    {
        var (task, early) = StartShare(request);
        return task is null ? Task.FromResult(early) : ShareAnswer.WaitAsync(task, () => RunOnAppThread(() => AbandonPick(task)), cancellation);
    }

    private (Task<string>? Task, ShareResult Early) StartShare(ShareRequest request)
    {
        if (!HasActivityHooks || _shareFilesMethod == 0)
        {
            return (null, ShareResult.Unavailable("the activity class " + MobileHosting.AndroidActivityClass + " in this app lacks the share hook; use a newer RecursiveAI.OnePlatform package"));
        }

        var spec = new StringBuilder();
        var staged = new List<string>();
        try
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in request.Files ?? [])
            {
                var path = file.Path;
                if (path is null)
                {
                    path = Path.Combine(Path.GetTempPath(), "oneplatform-share-" + Guid.NewGuid().ToString("N"));
                    File.WriteAllBytes(path, file.ReadAll());
                    staged.Add(path);
                }
                else if (path.AsSpan().ContainsAny('\t', '\n', '\r'))
                {
                    throw new ArgumentException("A shared file's path may not hold tabs or line breaks.", nameof(request));
                }
                else if (!File.Exists(path) || new FileInfo(path).Length > ShareFile.MaxBytes)
                {
                    throw new ArgumentException("The file '" + file.Name + "' is missing or larger than 64 MiB.", nameof(request));
                }

                var name = file.Name;
                for (var n = 2; !used.Add(name); n++)
                {
                    name = Path.GetFileNameWithoutExtension(file.Name) + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(file.Name);
                }

                spec.Append(file.MimeType).Append('\t').Append(name).Append('\t').Append(path).Append('\n');
            }

            var task = Begin((jni, id) =>
            {
                nint t = jni.NewString(request.Text ?? ""), ti = request.Title is null ? 0 : jni.NewString(request.Title), u = jni.NewString(request.Url ?? ""), f = jni.NewString(spec.ToString());
                try
                {
                    jni.CallVoid(Clazz, _shareFilesMethod, id, t, ti, u, f);
                }
                finally
                {
                    jni.DeleteLocal(f);
                    jni.DeleteLocal(u);
                    jni.DeleteLocal(ti);
                    jni.DeleteLocal(t);
                }
            }, out _);
            // The activity has copied the files into its share folder by the time the call returns.
            foreach (var p in staged)
            {
                TryDelete(p);
            }

            staged.Clear();
            return (task, default);
        }
        finally
        {
            foreach (var p in staged)
            {
                TryDelete(p);
            }
        }
    }
}

internal static class ShareAnswer
{
    /// <summary>Turns the activity's reply (<c>ok:</c>, empty for dismissed, <c>!reason</c>) into a result; <paramref name="abandon"/> runs when the wait is cancelled.</summary>
    public static async Task<ShareResult> WaitAsync(Task<string> task, Action abandon, CancellationToken cancellation)
    {
        string reply;
        using (cancellation.Register(abandon))
        {
            reply = await task.WaitAsync(cancellation).ConfigureAwait(true);
        }

        if (reply.StartsWith("ok:", StringComparison.Ordinal))
        {
            return new ShareResult(ShareStatus.Completed);
        }

        return reply.Length == 0 ? new ShareResult(ShareStatus.Cancelled) : ShareResult.Unavailable(reply.TrimStart('!'));
    }
}
