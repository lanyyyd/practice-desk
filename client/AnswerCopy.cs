using System;
using System.Runtime.InteropServices;

namespace Desk;

// Only accepted replies reach this method. Repainting a window must never
// replace something the user has subsequently copied in another application.
public static class AnswerCopy
{
    public enum Outcome { Skipped, Copied, Unavailable }

    public static Outcome TryCopy(Result result, bool enabled, Action<string> write)
    {
        if (!enabled || result.question.type != "short" ||
            result.AiAnswers is not [var text] || string.IsNullOrWhiteSpace(text))
            return Outcome.Skipped;

        try
        {
            write(text);
            return Outcome.Copied;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException
                                      or System.Security.SecurityException or UnauthorizedAccessException)
        {
            // Clipboard access can be denied or temporarily locked. Keep the answer visible.
            return Outcome.Unavailable;
        }
    }
}
