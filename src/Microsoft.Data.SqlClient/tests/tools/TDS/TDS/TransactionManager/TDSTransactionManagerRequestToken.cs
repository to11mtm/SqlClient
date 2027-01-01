// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;

using Microsoft.SqlServer.TDS.AllHeaders;

namespace Microsoft.SqlServer.TDS.TransactionManager
{
    /// <summary>
    /// Transaction manager request: begin, commit, roll back or save a transaction
    /// </summary>
    public class TDSTransactionManagerRequestToken : TDSPacketToken
    {
        /// <summary>
        /// All headers of the request
        /// </summary>
        public TDSAllHeadersToken AllHeaders { get; set; }

        /// <summary>
        /// What the client asks for
        /// </summary>
        public TDSTransactionManagerRequestType RequestType { get; set; }

        /// <summary>
        /// The rest of the request: isolation level, name and flags, depending on the type
        /// </summary>
        public byte[] Payload { get; set; } = Array.Empty<byte>();

        /// <summary>
        /// Inflation constructor
        /// </summary>
        public TDSTransactionManagerRequestToken(Stream source)
        {
            Inflate(source);
        }

        /// <inheritdoc/>
        public override bool Inflate(Stream source)
        {
            AllHeaders = new TDSAllHeadersToken();
            if (!AllHeaders.Inflate(source))
            {
                throw new ArgumentException("Failed to inflate all headers");
            }

            RequestType = (TDSTransactionManagerRequestType)TDSUtilities.ReadUShort(source);

            MemoryStream payload = new MemoryStream();
            byte[] buffer = new byte[256];
            int count;
            do
            {
                count = source.Read(buffer, 0, buffer.Length);
                payload.Write(buffer, 0, count);
            }
            while (count >= buffer.Length);
            Payload = payload.ToArray();

            return true;
        }

        /// <inheritdoc/>
        public override void Deflate(Stream destination)
        {
            AllHeaders?.Deflate(destination);
            TDSUtilities.WriteUShort(destination, (ushort)RequestType);
            destination.Write(Payload, 0, Payload.Length);
        }
    }
}
