using System.Runtime.InteropServices;

namespace DuetControlServer.Link.Protocol.FirmwareRequests;

/// <summary>
/// Request abort of the currently executing files
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 4)]
public struct AbortFileHeader
{
    /// <summary>
    /// Code channel running the file(s)
    /// </summary>
    public byte Channel;

    /// <summary>
    /// Indicates if all pending files are supposed to be aborted
    /// </summary>
    public byte AbortAll;

    /// <summary>
    /// Indicates if the files are aborted because the user has cancelled the job. RepRapFirmware of Duet3D sends 0 here
    /// </summary>
    public byte JobCancelled;
}
