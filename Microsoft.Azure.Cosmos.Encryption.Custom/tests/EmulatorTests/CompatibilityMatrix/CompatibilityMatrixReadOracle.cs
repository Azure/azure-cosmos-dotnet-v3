//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

#if NET8_0_OR_GREATER
namespace Microsoft.Azure.Cosmos.Encryption.Custom.EmulatorTests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;

    internal static class CompatibilityMatrixReadOracle
    {
        internal static async Task ValidatePagesAsync(
            Func<string, Task<(IReadOnlyList<string> Ids, string Continuation)>> readPageAsync,
            IReadOnlyCollection<string> expectedIds,
            IReadOnlyCollection<string> requiredOnOnePage = null,
            bool requireContinuation = false)
        {
            HashSet<string> remaining = new(expectedIds, StringComparer.Ordinal);
            HashSet<string> continuations = new(StringComparer.Ordinal);
            bool foundMixedPage = requiredOnOnePage == null;
            string continuation = null;
            do
            {
                (IReadOnlyList<string> ids, continuation) = await readPageAsync(continuation);
                foreach (string id in ids)
                {
                    if (!remaining.Remove(id))
                    {
                        throw new InvalidOperationException($"Unexpected or duplicate decrypted document '{id}'.");
                    }
                }

                if (!foundMixedPage && requiredOnOnePage.All(id => ids.Contains(id, StringComparer.Ordinal)))
                {
                    foundMixedPage = true;
                }

                if (!string.IsNullOrEmpty(continuation) && !continuations.Add(continuation))
                {
                    throw new InvalidOperationException("A continuation token repeated without advancing the read.");
                }
            }
            while (!string.IsNullOrEmpty(continuation));

            if (remaining.Count != 0)
            {
                throw new InvalidOperationException($"Decrypted results omitted: {string.Join(", ", remaining)}.");
            }

            if (!foundMixedPage)
            {
                throw new InvalidOperationException(
                    $"No decrypted page contained all of: {string.Join(", ", requiredOnOnePage)}.");
            }

            if (requireContinuation && continuations.Count == 0)
            {
                throw new InvalidOperationException("The paged read did not exercise continuation-token resumption.");
            }
        }

        internal static string ValidateMdeDecryptProcessor(
            IReadOnlyCollection<string> scopes,
            string requestedProcessor,
            string readPath)
        {
            const string Prefix = "EncryptionProcessor.Decrypt.Mde.";
            bool streamObserved = scopes.Contains(Prefix + "Stream", StringComparer.Ordinal);
            bool newtonsoftObserved = scopes.Contains(Prefix + "Newtonsoft", StringComparer.Ordinal);
            if (requestedProcessor == "Newtonsoft" && newtonsoftObserved && !streamObserved)
            {
                return "Newtonsoft";
            }

            if (requestedProcessor == "Stream")
            {
                if (streamObserved && !newtonsoftObserved)
                {
                    return "Stream";
                }

                if (readPath == "query" && newtonsoftObserved)
                {
                    return "Newtonsoft";
                }
            }

            throw new InvalidOperationException(
                $"Requested {requestedProcessor} decrypt processor was not observed without an unexpected fallback. Scopes=[{string.Join(", ", scopes)}]");
        }
    }
}
#endif
