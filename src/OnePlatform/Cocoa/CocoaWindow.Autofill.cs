namespace OnePlatform.Cocoa;

// macOS autofill. The system's password AutoFill and password managers read two things from a custom view: the text content type the view
// reports for the focused field (NSTextContentType), and the field's accessibility role, where a password field is a secure text field
// (AXTextField with the AXSecureTextField subrole, see CocoaAccessibilityMap) whose value reads as bullets and can be set.
internal sealed unsafe partial class CocoaWindow
{
    private const string AppKitPath = "/System/Library/Frameworks/AppKit.framework/AppKit";

    private static AutofillCapabilities? s_autofill;

    public override AutofillCapabilities Autofill => s_autofill ??= new AutofillCapabilities(
        AutofillSupport.Hints | AutofillSupport.Accessibility,
        AppleContentTypes.Mask(AppKitPath, "NSTextContentType"),
        "macOS fills a secure field through its accessibility value; the content type is reported for the focused field only. Autofill values arrive as AccessibleAction.SetValue.");

    /// <summary>The <c>NSTextContentType</c> of the focused field (the view's <c>contentType</c>), or 0 for none.</summary>
    internal nint ContentType => !TextInputActive ? 0 : AppleContentTypes.Lookup(AppKitPath, "NSTextContentType", EffectiveHint);

    private AutofillHint EffectiveHint =>
        TextInputOptions.Autofill == AutofillHint.None && TextInputOptions.Keyboard == KeyboardType.Password ? AutofillHint.CurrentPassword : TextInputOptions.Autofill;
}
