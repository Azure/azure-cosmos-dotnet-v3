//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace CompatMatrix.RunnerTestChild
{
    using System;
    using System.IO;
    using System.IO.Pipes;
    using System.Threading;
    using System.Threading.Tasks;

    internal static class Program
    {
        private const string Observation = "{\"kind\":\"observation\",\"scenarioId\":\"synthetic\",\"status\":\"pass\"}";
        private const string Completion = "{\"kind\":\"completion\",\"status\":\"pass\"}";

        private static async Task<int> Main(string[] args)
        {
            switch (args[0])
            {
                case "success":
                    Console.WriteLine(Observation);
                    Console.WriteLine(Completion);
                    return 0;
                case "stderr":
                    Console.Error.WriteLine("synthetic diagnostic");
                    Console.WriteLine(Completion);
                    return 0;
                case "nonzero":
                    Console.WriteLine(Completion);
                    return 7;
                case "missing-completion":
                    Console.WriteLine(Observation);
                    return 0;
                case "misplaced-completion":
                    Console.WriteLine(Completion);
                    Console.WriteLine(Observation);
                    return 0;
                case "duplicate-completion":
                    Console.WriteLine(Completion);
                    Console.WriteLine(Completion);
                    return 0;
                case "block":
                    using (NamedPipeClientStream ready = new(".", args[1], PipeDirection.Out))
                    {
                        await ready.ConnectAsync(30000);
                        using StreamWriter writer = new(ready);
                        await writer.WriteLineAsync(Environment.ProcessId.ToString());
                    }

                    await Task.Delay(Timeout.InfiniteTimeSpan);
                    return 0;
                default:
                    throw new ArgumentException("Unknown test child action.");
            }
        }
    }
}
