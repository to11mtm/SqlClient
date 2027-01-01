// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Microsoft.Data.SqlClient.PerformanceTests
{
    /// <summary>
    /// Measures asynchronous transactions that run at the same time: begin, insert one row, commit.
    /// Every transaction has its own open connection, so the connection pool is not measured.
    ///
    /// <see cref="BeginTransactionRunner"/> measures one transaction at a time, where a driver that
    /// blocks the calling thread is as fast as one that does not. The difference shows when one
    /// thread starts several transactions, and when the thread pool has few threads.
    ///
    /// The result depends on the round trip time to the server. A local server hides most of it.
    ///
    /// Related issue: #113
    /// </summary>
    public class AsyncTransactionRunner : BaseRunner
    {
        private SqlConnection[] _connections = [];
        private int _originalMinCompletionPortThreads;
        private int _originalMinWorkerThreads;
        private string _tableName = string.Empty;

        /// <summary>Number of transactions at the same time.</summary>
        [Params(1, 10, 50)]
        public int Transactions { get; set; }

        /// <summary>Opens the connections and creates the table.</summary>
        [GlobalSetup]
        public void Setup()
        {
            // A few threads, as in a small container. Restored in the cleanup.
            ThreadPool.GetMinThreads(
                out _originalMinWorkerThreads,
                out _originalMinCompletionPortThreads);
            if (!ThreadPool.SetMinThreads(4, _originalMinCompletionPortThreads))
            {
                throw new InvalidOperationException("The thread pool minimum was not accepted");
            }

            _connections = new SqlConnection[Transactions];
            for (int i = 0; i < Transactions; i++)
            {
                _connections[i] = new SqlConnection(s_config.ConnectionString);
                _connections[i].Open();
            }

            _tableName = $"[perf_AsyncTxn_{Guid.NewGuid():N}]";
            Execute($"CREATE TABLE {_tableName} (Id INT IDENTITY PRIMARY KEY, Value INT)");
        }

        /// <summary>Drops the table and closes the connections.</summary>
        [GlobalCleanup]
        public void Cleanup()
        {
            Execute($"DROP TABLE IF EXISTS {_tableName}");
            foreach (SqlConnection connection in _connections)
            {
                connection.Dispose();
            }

            SqlConnection.ClearAllPools();
            ThreadPool.SetMinThreads(_originalMinWorkerThreads, _originalMinCompletionPortThreads);
        }

        /// <summary>Keeps the table small, so later iterations insert into the same table.</summary>
        [IterationCleanup]
        public void IterationCleanup() => Execute($"TRUNCATE TABLE {_tableName}");

        /// <summary>One thread starts all transactions, as an event loop or an actor does.</summary>
        [Benchmark]
        public async Task StartedByOneThread()
        {
            Task[] tasks = new Task[Transactions];
            for (int i = 0; i < Transactions; i++)
            {
                tasks[i] = RunTransactionAsync(_connections[i]);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        /// <summary>Every transaction starts on the thread pool, as requests of a web server do.</summary>
        [Benchmark]
        public async Task StartedOnThreadPool()
        {
            Task[] tasks = new Task[Transactions];
            for (int i = 0; i < Transactions; i++)
            {
                SqlConnection connection = _connections[i];
                tasks[i] = Task.Run(() => RunTransactionAsync(connection));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        private async Task RunTransactionAsync(SqlConnection connection)
        {
            await using DbTransaction transaction =
                await connection.BeginTransactionAsync().ConfigureAwait(false);
            await using SqlCommand command = new(
                $"INSERT INTO {_tableName} (Value) VALUES (1)",
                connection,
                (SqlTransaction)transaction);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
        }

        private void Execute(string sql)
        {
            using SqlCommand command = new(sql, _connections[0]);
            command.ExecuteNonQuery();
        }
    }
}
