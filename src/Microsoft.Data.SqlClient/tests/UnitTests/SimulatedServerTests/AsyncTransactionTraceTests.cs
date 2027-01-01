// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET
#nullable enable

using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.SqlServer.TDS.Error;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;

/// <summary>
/// Verifies the event source traces of the asynchronous transaction methods. Every scope has to end,
/// and not before the server has answered. Other tests write events at the same time, so the tests
/// look for the ID of their own object and scope.
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class AsyncTransactionTraceTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly TdsServer _server = new(new TdsServerArguments());
    private readonly ManualResetEventSlim _answer = new(initialState: true);
    private TDSErrorToken? _error;

    public AsyncTransactionTraceTests()
    {
        _server.OnTransactionManagerRequestReceived = _ =>
        {
            _answer.Wait(TimeSpan.FromSeconds(5));
            return _error;
        };
        _server.Start();
    }

    public void Dispose()
    {
        _answer.Set();
        _server.Dispose();
    }

    /// <summary>Ensures the scope of BEGIN is written and ends.</summary>
    [Fact]
    public async Task BeginTransactionAsync_TracingEnabled_WritesScope()
    {
        // Arrange
        using TraceListener listener = new();
        using SqlConnection connection = await OpenAsync();

        // Act
        using DbTransaction transaction = await connection.BeginTransactionAsync();

        // Assert
        string scope = listener.GetScope(
            $"SqlConnection.BeginDbTransactionAsync | API | Object Id {connection.ObjectID},");
        Assert.True(listener.HasEnded(scope));
    }

    /// <summary>Ensures the scope of BEGIN ends when the server returns an error.</summary>
    [Fact]
    public async Task BeginTransactionAsync_ServerError_EndsScope()
    {
        // Arrange
        using TraceListener listener = new();
        using SqlConnection connection = await OpenAsync();
        _error = new TDSErrorToken(50000, 1, 16, "no transaction today");

        // Act
        await Assert.ThrowsAsync<SqlException>(
            () => connection.BeginTransactionAsync().AsTask().WaitAsync(s_timeout));

        // Assert
        string scope = listener.GetScope(
            $"SqlConnection.BeginDbTransactionAsync | API | Object Id {connection.ObjectID},");
        Assert.True(listener.HasEnded(scope));
    }

    /// <summary>Ensures the scope of COMMIT lasts until the server has answered.</summary>
    [Fact]
    public async Task CommitAsync_ServerHasNotAnswered_KeepsScopeOpen()
    {
        // Arrange
        using TraceListener listener = new();
        using SqlConnection connection = await OpenAsync();
        using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        Task commit = transaction.CommitAsync();
        string scope = listener.GetScope(
            $"SqlTransaction.CommitAsync | API | Object Id {transaction.ObjectId},");
        bool endedBeforeAnswer = listener.HasEnded(scope);
        _answer.Set();
        await commit.WaitAsync(s_timeout);

        // Assert
        Assert.False(endedBeforeAnswer);
        Assert.True(listener.HasEnded(scope));
    }

    /// <summary>Ensures the scope of ROLLBACK is written and ends.</summary>
    [Fact]
    public async Task RollbackAsync_TracingEnabled_WritesScope()
    {
        // Arrange
        using TraceListener listener = new();
        using SqlConnection connection = await OpenAsync();
        using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        // Act
        await transaction.RollbackAsync();

        // Assert
        string scope = listener.GetScope(
            $"SqlTransaction.RollbackAsync | API | Object Id {transaction.ObjectId},");
        Assert.True(listener.HasEnded(scope));
    }

    /// <summary>
    /// Ensures a savepoint name with braces is traced as it is. Scope texts are formatted twice,
    /// where such a name would throw.
    /// </summary>
    [Fact]
    public async Task SaveAsync_NameWithBraces_WritesScopeAndName()
    {
        // Arrange
        using TraceListener listener = new();
        using SqlConnection connection = await OpenAsync();
        using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        int internalId = transaction.InternalTransaction.ObjectID;

        // Act
        await transaction.SaveAsync("{point}");

        // Assert
        string scope = listener.GetScope(
            $"SqlTransaction.SaveAsync | API | Object Id {transaction.ObjectId},");
        Assert.True(listener.HasEnded(scope));
        Assert.Contains(
            listener.Messages,
            message => message.Contains($"Object Id {internalId}, Request Save, Name '{{point}}'"));
    }

    /// <summary>Opens a connection to the simulated server.</summary>
    /// <returns>The open connection.</returns>
    private async Task<SqlConnection> OpenAsync()
    {
        SqlConnection connection = new(
            new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{_server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false,
            }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>Collects the scope and trace events of the driver.</summary>
    private sealed class TraceListener : EventListener
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        /// <summary>Returns the ID of the only scope whose text starts like this.</summary>
        public string GetScope(string start) =>
            Assert.Single(Messages, message => message.StartsWith(start, StringComparison.Ordinal))
                .Split("Scope ")
                .Last();

        public bool HasEnded(string scope) => Messages.Contains($"Exit Scope {scope}");

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft.Data.SqlClient.EventSource")
            {
                EnableEvents(
                    eventSource,
                    EventLevel.Informational,
                    SqlClientEventSource.Keywords.Scope | SqlClientEventSource.Keywords.Trace);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.Payload is [string message, ..])
            {
                Messages.Enqueue(message);
            }
        }
    }
}

#endif
