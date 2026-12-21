namespace Microsoft.Azure.Cosmos.Encryption.Tests.Contracts
{
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    [TestCategory("Windows")]
    [TestCategory("UpdateContract")]
    [TestClass]
    public class ContractEnforcementTests
    {
        /// <summary>
        /// Validates the public API against the baseline for the test target framework.
        /// The net6.0 tests use the library's netstandard2.0 asset; net10.0 and net11.0
        /// use their matching assets. Run UpdateContracts.ps1 from the repository root
        /// to regenerate all three baselines.
        /// </summary>
        [TestMethod]
        public void ContractChanges()
        {
            Cosmos.Tests.Contracts.ContractEnforcement.ValidateContract(
                dllName: "Microsoft.Azure.Cosmos.Encryption.Custom",
                contractType: Cosmos.Tests.Contracts.ContractType.Standard,
                baselinePattern: "DotNetSDKEncryptionCustomAPI",
                breakingChangesPattern: "DotNetSDKEncryptionCustomAPIChanges");
        }
    }
}
