namespace Microsoft.Azure.Cosmos.Encryption.Tests.Contracts
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using Microsoft.Azure.Cosmos.Tests.Contracts;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using Newtonsoft.Json.Linq;

    [TestCategory("Windows")]
    [TestCategory("UpdateContract")]
    [TestClass]
    public class ContractEnforcementTests
    {
        /// <summary>
        /// This test validates the public API surface against a baseline contract.
        /// 
        /// IMPORTANT: Because the library multi-targets (netstandard2.0 + net8.0) and uses
        /// conditional compilation (#if NET8_0_OR_GREATER), the API surface differs between
        /// .NET versions. Therefore:
        /// 
        /// - When running on net6.0: validates against DotNetSDKEncryptionCustomAPI.net6.json
        /// - When running on net8.0: validates against DotNetSDKEncryptionCustomAPI.net8.json
        /// 
        /// There is NO generic fallback - each supported framework MUST have its own baseline.
        /// 
        /// To update baselines, run: UpdateContracts.ps1 from the repository root.
        /// This script runs tests on BOTH net6.0 and net8.0 to generate both baselines.
        /// </summary>
        [TestMethod]
        public void ContractChanges()
        {
            ContractEnforcement.ValidateContract(
                dllName: "Microsoft.Azure.Cosmos.Encryption.Custom",
                contractType: ContractType.Standard,
                baselinePattern: "DotNetSDKEncryptionCustomAPI",
                breakingChangesPattern: "DotNetSDKEncryptionCustomAPIChanges");
        }

        [TestMethod]
        public void Preview07Contract_RemainsACompatibleSubset()
        {
            string releasedJson = File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "Contracts", "DotNetSDKEncryptionCustomAPI.preview07.json"));
            string currentJson = ContractEnforcement.GetCurrentContract("Microsoft.Azure.Cosmos.Encryption.Custom");
            Dictionary<string, HashSet<string>> releasedTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            Dictionary<string, HashSet<string>> currentTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            AddTypes((JObject)JObject.Parse(releasedJson)["Subclasses"], releasedTypes);
            AddTypes((JObject)JObject.Parse(currentJson)["Subclasses"], currentTypes);

            foreach (KeyValuePair<string, HashSet<string>> releasedType in releasedTypes)
            {
                Assert.IsTrue(
                    currentTypes.TryGetValue(releasedType.Key, out HashSet<string> currentMembers),
                    $"Released public type is missing or incompatible: {releasedType.Key}");

                foreach (string releasedMember in releasedType.Value)
                {
                    Assert.IsTrue(
                        currentMembers.Contains(releasedMember),
                        $"Released public member is missing or incompatible: {releasedType.Key} :: {releasedMember}");
                }
            }
        }

        private static void AddTypes(JObject typeMap, Dictionary<string, HashSet<string>> types)
        {
            foreach (JProperty typeProperty in typeMap.Properties())
            {
                JObject type = (JObject)typeProperty.Value;
                if (!types.TryGetValue(typeProperty.Name, out HashSet<string> members))
                {
                    members = new HashSet<string>(StringComparer.Ordinal);
                    types.Add(typeProperty.Name, members);
                }

                foreach (JProperty member in ((JObject)type["Members"]).Properties())
                {
                    // Attribute messages are not part of the released member signature.
                    members.Add($"{member.Value["Type"]}|{member.Value["MethodInfo"]}");
                }

                AddTypes((JObject)type["Subclasses"], types);
                AddTypes((JObject)type["NestedTypes"], types);
            }
        }
    }
}
