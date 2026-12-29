namespace SuperPwsh

open System
open System.ComponentModel
open System.Diagnostics
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private Limits =
    { mutable ProcessTime: int64
      mutable JobTime: int64
      mutable Flags: uint32
      mutable MinimumWorkingSet: unativeint
      mutable MaximumWorkingSet: unativeint
      mutable ActiveProcessLimit: uint32
      mutable Affinity: unativeint
      mutable PriorityClass: uint32
      mutable SchedulingClass: uint32
      mutable ReadOps: uint64
      mutable WriteOps: uint64
      mutable OtherOps: uint64
      mutable ReadBytes: uint64
      mutable WriteBytes: uint64
      mutable OtherBytes: uint64
      mutable ProcessMemory: unativeint
      mutable JobMemory: unativeint
      mutable PeakProcessMemory: unativeint
      mutable PeakJobMemory: unativeint }

module internal ChildLifetime =
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern SafeFileHandle private CreateJobObjectW(nativeint attributes, nativeint name)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private SetInformationJobObject(SafeFileHandle job, int kind, Limits& limits, int length)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle proc)

    let Bind (proc: Process) =
        let mutable limits = Unchecked.defaultof<Limits>
        limits.Flags <- 0x2000u // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        let job = CreateJobObjectW(0n, 0n)
        if job.IsInvalid ||
           not (SetInformationJobObject(job, 9, &limits, Marshal.SizeOf<Limits>())) ||
           not (AssignProcessToJobObject(job, proc.SafeHandle)) then
            let failure = Win32Exception(Marshal.GetLastWin32Error())
            job.Dispose()
            raise failure
        job
