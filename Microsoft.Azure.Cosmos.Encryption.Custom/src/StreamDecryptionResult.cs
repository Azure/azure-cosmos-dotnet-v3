//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    using System.IO;

    internal readonly struct StreamDecryptionResult
    {
        internal StreamDecryptionResult(Stream content, DecryptionContext context)
        {
            this.Content = content;
            this.Context = context;
        }

        internal Stream Content { get; }

        internal DecryptionContext Context { get; }
    }
}
