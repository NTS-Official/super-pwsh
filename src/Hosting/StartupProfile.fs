namespace SuperPwsh

open System
open System.Diagnostics

module internal StartupProfile =
    let enabled = Environment.GetEnvironmentVariable("SUPERPWSH_PROFILE_STARTUP") = "1"

    let inline measure name action =
        if not enabled then action ()
        else
            let start = Stopwatch.GetTimestamp()
            try action ()
            finally
                let elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds
                Console.Error.WriteLine($"[SuperPwsh] {name} {elapsed:F2} ms")
