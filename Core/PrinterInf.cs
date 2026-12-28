using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PrintControl;

public sealed record DriverPackageModel(string Name, string Inf)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => $"{Name}  ·  {Inf}";
}

public sealed record DriverPackageModels(DriverPackageModel[] Models);

internal static class PrinterInf
{
    private static readonly Guid PrinterClass = new("4d36e979-e325-11ce-bfc1-08002be10318");

    public static IEnumerable<string> ReadModels(string path)
    {
        const uint infStyleWin4 = 2;
        using var inf = SetupOpenInfFileW(path, null, infStyleWin4, IntPtr.Zero);
        if (inf.IsInvalid || !IsPrinter(inf) || !SetupFindFirstLineW(inf, "Manufacturer", null, out var manufacturer)) yield break;

        var section = new StringBuilder(513);
        var field = new StringBuilder(513);
        var seenSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        do
        {
            if (!SetupDiGetActualModelsSectionW(ref manufacturer, IntPtr.Zero, section, section.Capacity, IntPtr.Zero, IntPtr.Zero)) continue;
            var name = section.ToString();
            if (!seenSections.Add(name) || !SetupFindFirstLineW(inf, name, null, out var model)) continue;
            do
            {
                if (!SetupGetStringFieldW(ref model, 0, field, field.Capacity, IntPtr.Zero)) continue;
                var description = field.ToString().Trim();
                if (description.Length > 0 && seenNames.Add(description)) yield return description;
            } while (MoveNext(ref model));
        } while (MoveNext(ref manufacturer));
    }

    private static bool IsPrinter(InfHandle inf)
    {
        var value = new StringBuilder(513);
        if (SetupFindFirstLineW(inf, "Version", "Class", out var field) &&
            SetupGetStringFieldW(ref field, 1, value, value.Capacity, IntPtr.Zero) &&
            value.ToString().Equals("Printer", StringComparison.OrdinalIgnoreCase)) return true;
        return SetupFindFirstLineW(inf, "Version", "ClassGuid", out field) &&
            SetupGetStringFieldW(ref field, 1, value, value.Capacity, IntPtr.Zero) &&
            Guid.TryParse(value.ToString(), out var guid) && guid == PrinterClass;
    }

    private static bool MoveNext(ref InfContext current)
    {
        if (!SetupFindNextLine(ref current, out var next)) return false;
        current = next;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InfContext
    {
        public IntPtr Inf;
        public IntPtr CurrentInf;
        public uint Section;
        public uint Line;
    }

    private sealed class InfHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public InfHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle()
        {
            SetupCloseInfFile(handle);
            return true;
        }
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern InfHandle SetupOpenInfFileW(string fileName, string? infClass, uint infStyle, IntPtr errorLine);

    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern void SetupCloseInfFile(IntPtr infHandle);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupFindFirstLineW(InfHandle inf, string section, string? key, out InfContext context);

    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupFindNextLine(ref InfContext context, out InfContext next);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupGetStringFieldW(ref InfContext context, uint field, StringBuilder output, int length, IntPtr required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupDiGetActualModelsSectionW(ref InfContext context, IntPtr alternate, StringBuilder output,
        int length, IntPtr required, IntPtr reserved);
}
