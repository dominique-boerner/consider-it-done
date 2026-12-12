using ConsiderItDone.Core;

namespace ConsiderItDone.Cli;

/// <summary>Reads the text in the clipboard, with what the system brings for it.</summary>
public static class Clipboard
{
    public static async Task<string> ReadAsync()
    {
        (string File, string[] Args)[] readers = OperatingSystem.IsWindows()
            ? [("powershell", ["-NoProfile", "-Command", "[Console]::OutputEncoding = [Text.Encoding]::UTF8; Get-Clipboard -Raw"])]
            : OperatingSystem.IsMacOS()
                ? [("pbpaste", [])]
                : [("wl-paste", ["--no-newline"]), ("xclip", ["-o", "-selection", "clipboard"]), ("xsel", ["--clipboard", "--output"])];

        foreach (var (file, args) in readers)
        {
            try
            {
                var result = await Proc.RunAsync(file, args, Directory.GetCurrentDirectory(), default);
                if (result.Code == 0) return result.Out.ReplaceLineEndings("\n").Trim();
            }
            catch (PipelineException)
            {
                // Not installed; the next one may be.
            }
        }

        throw new PipelineException(
            OperatingSystem.IsLinux()
                ? "The clipboard could not be read: install wl-clipboard, xclip or xsel, or use 'cid run -f <file>'."
                : "The clipboard could not be read. Use 'cid run -f <file>'.");
    }
}
