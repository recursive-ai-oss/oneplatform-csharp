namespace OnePlatform;

/// <summary>
/// The fields of the page's form that are not being typed in, as UIKit text fields UIKit can see. The app draws its own fields, so the system's
/// credential sheet and the suggestion chips only know the one text input view that has the keyboard; given a user name there, they also fill the
/// form's password into a secure text field they find next to it. These stand-ins are those fields: invisible, never touched, one per described
/// field that is not focused, with the content type of its hint. What the system writes into one is read back and reported as an
/// <see cref="PlatformEventKind.AutofillFill"/> for that field's id.
/// </summary>
internal static class IosAutofill
{
    private sealed class Shadow(int id, nint view)
    {
        public int Id { get; } = id;

        public nint View { get; } = view;
    }

    // Main thread only.
    private static readonly List<Shadow> s_shadows = [];

    /// <summary>Replaces the stand-ins with ones for <paramref name="fields"/> (all but the focused one). Any thread.</summary>
    internal static void Describe(IReadOnlyList<AutofillField> fields, int focusedId)
    {
        AutofillField[] copy = [.. fields];
        IosObjc.OnMain(() =>
        {
            Remove();
            var root = IosUi.View;
            if (root == 0)
            {
                return;
            }

            var scale = IosObjc.Dbl(root, IosObjc.Sel("contentScaleFactor"));
            if (scale <= 0)
            {
                scale = 1;
            }

            foreach (var f in copy)
            {
                var hint = f.Hint == AutofillHint.None && f.IsSecret ? AutofillHint.CurrentPassword : f.Hint;
                if (f.Id == focusedId || !f.IsVisible || hint is AutofillHint.None or AutofillHint.Off)
                {
                    continue;
                }

                var type = AppleContentTypes.Lookup(IosText.UIKitPath, "UITextContentType", hint);
                if (type == 0)
                {
                    continue;
                }

                var frame = new CGRect
                {
                    Origin = new CGPoint { X = f.Bounds.X / scale, Y = f.Bounds.Y / scale },
                    Size = new CGSize { Width = Math.Max(1, f.Bounds.Width / scale), Height = Math.Max(1, f.Bounds.Height / scale) },
                };
                var view = IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UITextField")), IosObjc.Sel("initWithFrame:"), frame);
                IosObjc.Void(view, IosObjc.Sel("setTextContentType:"), type);
                IosObjc.Void(view, IosObjc.Sel("setSecureTextEntry:"), f.IsPassword ? (byte)1 : (byte)0);
                IosObjc.Void(view, IosObjc.Sel("setAutocorrectionType:"), (nint)1);
                IosObjc.Void(view, IosObjc.Sel("setAutocapitalizationType:"), (nint)0);
                // Nearly clear, not hidden: UIKit leaves hidden and fully transparent views out of the form it offers to fill.
                IosObjc.Void(view, IosObjc.Sel("setAlpha:"), 0.01);
                IosObjc.Void(view, IosObjc.Sel("setUserInteractionEnabled:"), (byte)0);
                IosObjc.Void(view, IosObjc.Sel("setIsAccessibilityElement:"), (byte)0);
                IosObjc.Void(root, IosObjc.Sel("addSubview:"), view);
                s_shadows.Add(new Shadow(f.Id, view));
            }
        });
    }

    /// <summary>Drops the stand-ins: the form is done. Any thread.</summary>
    internal static void Clear() => IosObjc.OnMain(Remove);

    private static void Remove()
    {
        foreach (var s in s_shadows)
        {
            IosObjc.Void(s.View, IosObjc.Sel("removeFromSuperview"));
            IosObjc.objc_release(s.View);
        }

        s_shadows.Clear();
    }

    /// <summary>
    /// Reports what the system wrote into the stand-ins since the last call, and empties them so the next fill of the same value is seen too.
    /// Called when the keyboard comes back after the credential sheet, when the scene is active again and on a text change. Main thread.
    /// </summary>
    internal static void Scan()
    {
        foreach (var s in s_shadows)
        {
            var text = IosObjc.ToManaged(IosObjc.Obj(s.View, IosObjc.Sel("text")));
            if (text.Length == 0)
            {
                continue;
            }

            IosObjc.Void(s.View, IosObjc.Sel("setText:"), (nint)0);
            IosAppHost.Current?.Post(new IosEvent { Kind = IosEventKind.Autofill, Id = s.Id, Text = text });
        }
    }
}
