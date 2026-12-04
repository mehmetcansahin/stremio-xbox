using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Stremio.Diagnostics;

/// <summary>
/// Records a runtime diagnostic and, when there is one, the exception behind
/// it. Services take this instead of calling the shell's diagnostics. The
/// compiler fills in the calling member and line: a Release/NativeAOT stack
/// stops at the WinRT ABI boundary, so the caller is the reliable origin.
/// </summary>
internal delegate Task RuntimeDiagnosticSink(
    string context,
    Exception? exception,
    [CallerMemberName] string caller = "",
    [CallerLineNumber] int callerLine = 0);
