// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET
#nullable enable

using System;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>
    /// Verifies asynchronous transactions that overlap on one connection. Only MARS lets a second
    /// request start while the first one waits, and the simulated server has no MARS.
    /// </summary>
    [Trait("Set", "3")]
    public class AsyncTransactionMarsTest
    {
        /// <summary>
        /// Ensures a second BEGIN is rejected while the first one waits for its answer, and that the
        /// first transaction works: what it wrote is gone after its rollback.
        /// </summary>
        [ConditionalFact(
            typeof(DataTestUtility),
            nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsNotAzureSynapse))]
        public async Task BeginTransactionAsync_OtherBeginPending_ThrowsAndKeepsFirstTransaction()
        {
            // Arrange
            using SqlConnection connection = new(
                new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString)
                {
                    MultipleActiveResultSets = true,
                    Pooling = false,
                }.ConnectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, null, "CREATE TABLE #overlap (Id INT)");

            // Act
            Task<DbTransaction> first = connection.BeginTransactionAsync().AsTask();
            Task<DbTransaction> second = connection.BeginTransactionAsync().AsTask();
            Exception? exception = await Record.ExceptionAsync(() => second);
            using SqlTransaction transaction = (SqlTransaction)await first;
            await ExecuteAsync(connection, transaction, "INSERT INTO #overlap VALUES (1)");
            await transaction.RollbackAsync();
            object? rows = await ExecuteAsync(connection, null, "SELECT COUNT(*) FROM #overlap");
            object? level = await ExecuteAsync(connection, null, "SELECT @@TRANCOUNT");

            // Assert
            Assert.IsType<InvalidOperationException>(exception);
            Assert.Equal(0, rows);
            Assert.Equal(0, level);
        }

        private static async Task<object?> ExecuteAsync(
            SqlConnection connection,
            SqlTransaction? transaction,
            string sql)
        {
            using SqlCommand command = new(sql, connection, transaction);
            return await command.ExecuteScalarAsync();
        }
    }
}

#endif
