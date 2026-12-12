using System.Threading.Tasks;

namespace OnePlatform;

// The activity's form pickers (opPickDate, opPickOptions, opPickColor in OnePlatformActivity). They answer through nativePicked like the
// file pickers, so they share its request table.
public sealed unsafe partial class AndroidActivityHost
{
    private nint _pickDateMethod, _pickOptionsMethod, _pickColorMethod;

    private void BindPickerHooks(nint cls)
    {
        _pickDateMethod = _mainJni.GetMethodId(cls, "opPickDate", "(IILjava/lang/String;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;)V");
        _pickOptionsMethod = _mainJni.GetMethodId(cls, "opPickOptions", "(ILjava/lang/String;ZLjava/lang/String;)V");
        _pickColorMethod = _mainJni.GetMethodId(cls, "opPickColor", "(IIZLjava/lang/String;)V");
    }

    /// <summary>Whether the activity has the form picker hooks.</summary>
    internal bool HasFormPickers => HasActivityHooks && _pickDateMethod != 0 && _pickOptionsMethod != 0 && _pickColorMethod != 0;

    /// <summary>Shows the date or time dialog (kind 0 date, 1 time, 2 both); the reply is empty, <c>!reason</c> or <c>ok:</c> and a stamp. App thread.</summary>
    internal Task<string> PickDate(int kind, string initial, string min, string max, string title, out int request) =>
        Begin((jni, id) =>
        {
            nint i = jni.NewString(initial), lo = jni.NewString(min), hi = jni.NewString(max), t = jni.NewString(title);
            try
            {
                jni.CallVoid(_activity->Clazz, _pickDateMethod, id, kind, i, lo, hi, t);
            }
            finally
            {
                jni.DeleteLocal(t);
                jni.DeleteLocal(hi);
                jni.DeleteLocal(lo);
                jni.DeleteLocal(i);
            }
        }, out request);

    /// <summary>Shows the list dialog; the reply is empty, <c>!reason</c> or <c>ok:</c> and indexes. App thread.</summary>
    internal Task<string> PickOptions(string items, bool multiple, string title, out int request) =>
        Begin((jni, id) =>
        {
            nint i = jni.NewString(items), t = jni.NewString(title);
            try
            {
                jni.CallVoid(_activity->Clazz, _pickOptionsMethod, id, i, multiple ? 1 : 0, t);
            }
            finally
            {
                jni.DeleteLocal(t);
                jni.DeleteLocal(i);
            }
        }, out request);

    /// <summary>Shows the colour dialog; the reply is empty, <c>!reason</c> or <c>ok:</c> and AARRGGBB in hex. App thread.</summary>
    internal Task<string> PickColor(int argb, bool alpha, string title, out int request) =>
        Begin((jni, id) =>
        {
            var t = jni.NewString(title);
            try
            {
                jni.CallVoid(_activity->Clazz, _pickColorMethod, id, argb, alpha ? 1 : 0, t);
            }
            finally
            {
                jni.DeleteLocal(t);
            }
        }, out request);
}
