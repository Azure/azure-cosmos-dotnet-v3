//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos.Encryption.Custom
{
    /// <summary>
    /// API for JSON processing
    /// </summary>
    internal enum JsonProcessor
    {
        /// <summary>
        /// Newtonsoft.Json
        /// </summary>
        Newtonsoft,

#if NET8_0_OR_GREATER
        /// <summary>
        /// Ut8JsonReader/Writer
        /// </summary>
        /// <remarks>Available in the .NET 10 and .NET 11 assets only.</remarks>
        Stream,
#endif
    }
}