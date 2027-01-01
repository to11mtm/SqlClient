// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.SqlServer.TDS.TransactionManager
{
    /// <summary>
    /// Kind of a transaction manager request
    /// </summary>
    public enum TDSTransactionManagerRequestType : ushort
    {
        GetDTCAddress = 0,
        Propagate = 1,
        Begin = 5,
        Promote = 6,
        Commit = 7,
        Rollback = 8,
        Save = 9
    }
}
