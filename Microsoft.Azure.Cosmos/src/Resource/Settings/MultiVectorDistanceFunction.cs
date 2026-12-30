//------------------------------------------------------------
// Copyright (c) Microsoft Corporation.  All rights reserved.
//------------------------------------------------------------

namespace Microsoft.Azure.Cosmos
{
    using System.Runtime.Serialization;

    /// <summary>Defines the final scoring function for a multi-vector embedding.</summary>
#if PREVIEW
    public
#else
    internal
#endif
    enum MultiVectorDistanceFunction
    {
        /// <summary>Scores candidates using the multi-vector representations.</summary>
        [EnumMember(Value = "maxsim")]
        MaxSim
    }
}