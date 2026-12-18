//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace CompatMatrix
{
    using System;
    using System.IO;
    using System.Reflection;
    using System.Security.Cryptography;
    using Microsoft.Azure.Cosmos;
    using Microsoft.Azure.Cosmos.Encryption.Custom;
    using Microsoft.Data.Encryption.Cryptography;
    using Newtonsoft.Json;

    public static class Program
    {
#if COMPAT_CURRENT
        private const string WorkerRole = "current";
#else
        private const string WorkerRole = "released";
#endif

        public static int Main(string[] args)
        {
            try
            {
                if (args.Length != 1 || args[0] != "--action=identity")
                {
                    throw new ArgumentException("Only the identity action is available.");
                }

                EmitIdentity();
                Emit(new WorkerRecord
                {
                    Kind = "completion",
                    Role = WorkerRole,
                    Status = "pass",
                    Detail = "action=identity;failures=0",
                });
                return 0;
            }
            catch (Exception exception)
            {
                Emit(new WorkerRecord
                {
                    Kind = "error",
                    Role = WorkerRole,
                    Status = "fail",
                    Detail = $"{exception.GetType().Name}: {exception.Message}",
                });
                Emit(new WorkerRecord
                {
                    Kind = "completion",
                    Role = WorkerRole,
                    Status = "fail",
                    Detail = "action=identity;unhandled",
                });
                return 1;
            }
        }

        private static int EmitIdentity()
        {
            Assembly assembly = typeof(EncryptionContainerExtensions).Assembly;
            string assemblyPath = assembly.Location;
            string informationalVersion = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion ?? "<missing>";

            Emit(new WorkerRecord
            {
                Kind = "identity",
                Role = WorkerRole,
                PackageVersion = informationalVersion.Split('+')[0],
                InformationalVersion = informationalVersion,
                AssemblyVersion = assembly.GetName().Version?.ToString(),
                AssemblyMvid = assembly.ManifestModule.ModuleVersionId.ToString("D"),
                AssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))),
                AssemblyPath = assemblyPath,
                CosmosVersion = typeof(CosmosClient).Assembly.GetName().Version?.ToString(),
                MdeVersion = typeof(EncryptionKeyStoreProvider).Assembly.GetName().Version?.ToString(),
            });
            return 0;
        }

        private static void Emit(WorkerRecord record)
        {
            Console.Out.WriteLine(JsonConvert.SerializeObject(record, Formatting.None));
        }

        private sealed class WorkerRecord
        {
            public string Kind { get; set; }

            public string Role { get; set; }

            public string Status { get; set; }

            public string Detail { get; set; }

            public string PackageVersion { get; set; }

            public string InformationalVersion { get; set; }

            public string AssemblyVersion { get; set; }

            public string AssemblyMvid { get; set; }

            public string AssemblySha256 { get; set; }

            public string AssemblyPath { get; set; }

            public string CosmosVersion { get; set; }

            public string MdeVersion { get; set; }
        }
    }
}
