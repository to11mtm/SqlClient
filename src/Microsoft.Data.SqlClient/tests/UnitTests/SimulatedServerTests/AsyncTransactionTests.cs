// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET
#nullable enable

using System;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.SqlServer.TDS.Error;
using Microsoft.SqlServer.TDS.Servers;
using Microsoft.SqlServer.TDS.TransactionManager;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;

/// <summary>
/// Verifies that the asynchronous transaction methods give the calling thread back while the server
/// works, and that the connection stays in a defined state meanwhile.
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class AsyncTransactionTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly TdsServer _server = new(new TdsServerArguments());
    private readonly ManualResetEventSlim _answer = new(initialState: true);
    private readonly ConcurrentQueue<TDSTransactionManagerRequestType> _requests = new();
    private TDSErrorToken? _error;

    public AsyncTransactionTests()
    {
        _server.OnTransactionManagerRequestReceived = request =>
        {
            _requests.Enqueue(request.RequestType);
            // A blocking client never opens the gate, so it has to open by itself for the test to
            // fail and not hang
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

    /// <summary>Ensures BEGIN does not hold the calling thread for the round trip.</summary>
    [Fact]
    public async Task BeginTransactionAsync_ServerHasNotAnswered_ReturnsPendingTask()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        _answer.Reset();

        // Act
        ValueTask<DbTransaction> begin =
            connection.BeginTransactionAsync(IsolationLevel.Serializable);
        bool pending = !begin.IsCompleted;
        _answer.Set();
        using DbTransaction transaction = await begin.AsTask().WaitAsync(s_timeout);

        // Assert
        Assert.True(pending);
        Assert.IsType<SqlTransaction>(transaction);
        Assert.Equal(IsolationLevel.Serializable, transaction.IsolationLevel);
        Assert.Same(connection, transaction.Connection);
    }

    /// <summary>
    /// Ensures COMMIT does not hold the calling thread for the round trip and completes the
    /// transaction.
    /// </summary>
    [Fact]
    public async Task CommitAsync_ServerHasNotAnswered_ReturnsPendingTask()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        using DbTransaction transaction = await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        Task commit = transaction.CommitAsync();
        bool pending = !commit.IsCompleted;
        _answer.Set();
        await commit.WaitAsync(s_timeout);

        // Assert
        Assert.True(pending);
        Assert.Null(transaction.Connection);
        Assert.Equal(
            [TDSTransactionManagerRequestType.Begin, TDSTransactionManagerRequestType.Commit],
            _requests);
    }

    /// <summary>
    /// Ensures ROLLBACK does not hold the calling thread for the round trip and completes the
    /// transaction.
    /// </summary>
    [Fact]
    public async Task RollbackAsync_ServerHasNotAnswered_ReturnsPendingTask()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        using DbTransaction transaction = await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        Task rollback = transaction.RollbackAsync();
        bool pending = !rollback.IsCompleted;
        _answer.Set();
        await rollback.WaitAsync(s_timeout);

        // Assert
        Assert.True(pending);
        Assert.Null(transaction.Connection);
        Assert.Equal(
            [TDSTransactionManagerRequestType.Begin, TDSTransactionManagerRequestType.Rollback],
            _requests);
    }

    /// <summary>
    /// Ensures creating a savepoint does not hold the calling thread, and keeps the transaction
    /// open.
    /// </summary>
    [Fact]
    public async Task SaveAsync_ServerHasNotAnswered_ReturnsPendingTask()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        using DbTransaction transaction = await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        Task save = transaction.SaveAsync("point");
        bool pending = !save.IsCompleted;
        _answer.Set();
        await save.WaitAsync(s_timeout);

        // Assert
        Assert.True(pending);
        Assert.Same(connection, transaction.Connection);
    }

    /// <summary>
    /// Ensures disposing an open transaction rolls it back without holding the calling thread.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_OpenTransaction_RollsBackWithPendingTask()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        DbTransaction transaction = await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        ValueTask dispose = transaction.DisposeAsync();
        bool pending = !dispose.IsCompleted;
        _answer.Set();
        await dispose.AsTask().WaitAsync(s_timeout);

        // Assert
        Assert.True(pending);
        Assert.Equal(
            [TDSTransactionManagerRequestType.Begin, TDSTransactionManagerRequestType.Rollback],
            _requests);
    }

    /// <summary>
    /// Ensures a committed transaction needs no second request when it is disposed.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_CommittedTransaction_SendsNothing()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        DbTransaction transaction = await connection.BeginTransactionAsync();
        await transaction.CommitAsync();

        // Act
        await transaction.DisposeAsync();

        // Assert
        Assert.Equal(
            [TDSTransactionManagerRequestType.Begin, TDSTransactionManagerRequestType.Commit],
            _requests);
    }

    /// <summary>
    /// Ensures a token that is already cancelled stops the request before it is sent.
    /// </summary>
    [Fact]
    public async Task CommitAsync_TokenAlreadyCancelled_SendsNothing()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        using DbTransaction transaction = await connection.BeginTransactionAsync();

        // Act
        Task commit = transaction.CommitAsync(new CancellationToken(canceled: true));

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit);
        Assert.Equal([TDSTransactionManagerRequestType.Begin], _requests);
        Assert.Same(connection, transaction.Connection);
    }

    /// <summary>
    /// Ensures cancelling does not abandon a COMMIT that was sent, because nobody could tell then
    /// whether it was done.
    /// </summary>
    [Fact]
    public async Task CommitAsync_TokenCancelledAfterSending_StillCommits()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        using DbTransaction transaction = await connection.BeginTransactionAsync();
        using CancellationTokenSource source = new();
        _answer.Reset();

        // Act
        Task commit = transaction.CommitAsync(source.Token);
        source.Cancel();
        _answer.Set();
        await commit.WaitAsync(s_timeout);

        // Assert
        Assert.Null(transaction.Connection);
    }

    /// <summary>
    /// Ensures an error of the server reaches the caller, and the connection can be used
    /// afterwards.
    /// </summary>
    [Fact]
    public async Task BeginTransactionAsync_ServerError_ThrowsAndKeepsConnectionUsable()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        _error = new TDSErrorToken(50000, 1, 16, "no transaction today");

        // Act
        SqlException exception = await Assert.ThrowsAsync<SqlException>(
            () => connection.BeginTransactionAsync().AsTask().WaitAsync(s_timeout));
        _error = null;
        using DbTransaction transaction =
            await connection.BeginTransactionAsync().AsTask().WaitAsync(s_timeout);

        // Assert
        Assert.Equal(50000, exception.Number);
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Same(connection, transaction.Connection);
    }

    /// <summary>
    /// Ensures nothing else can use the connection while it waits, as with a pending command.
    /// </summary>
    [Fact]
    public async Task CommitAsync_Pending_RejectsOtherCommands()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        using SqlCommand command = new("SELECT 1", connection, transaction);
        _answer.Reset();

        // Act
        Task commit = transaction.CommitAsync();
        Exception? exception = await Record.ExceptionAsync(() => command.ExecuteScalarAsync());
        _answer.Set();
        await commit.WaitAsync(s_timeout);

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    /// <summary>
    /// Ensures closing the connection ends a pending COMMIT with an error, and does not leave
    /// it waiting.
    /// </summary>
    [Fact]
    public async Task CommitAsync_ConnectionClosedWhilePending_Fails()
    {
        // Arrange
        SqlConnection connection = await OpenAsync();
        DbTransaction transaction = await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        Task commit = transaction.CommitAsync();
        connection.Close();
        Exception? exception = await Record.ExceptionAsync(
            () => commit.WaitAsync(TimeSpan.FromSeconds(4)));

        // Assert
        Assert.NotNull(exception);
        Assert.IsNotType<TimeoutException>(exception);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    /// <summary>
    /// Ensures a COMMIT that takes longer than the connection timeout fails, and the connection is
    /// not used again, because its state is unknown.
    /// </summary>
    [Fact]
    public async Task CommitAsync_ServerTooSlow_ThrowsTimeoutAndClosesConnection()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync(connectTimeout: 1);
        DbTransaction transaction = await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        SqlException exception = await Assert.ThrowsAsync<SqlException>(
            () => transaction.CommitAsync().WaitAsync(s_timeout));

        // Assert
        Assert.Equal(-2, exception.Number);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    /// <summary>
    /// Ensures BEGIN is rejected while another one waits for its answer, and leaves the pending
    /// transaction of the other one alone. With MARS, the connection does not count as busy then.
    /// The simulated server has no MARS, so the test sets the pending transaction itself.
    /// </summary>
    [Fact]
    public async Task BeginTransactionAsync_OtherBeginPending_ThrowsAndKeepsPendingTransaction()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        SqlInternalTransaction pending = SetPendingTransaction(connection);

        // Act
        Exception? exception = await Record.ExceptionAsync(
            () => connection.BeginTransactionAsync().AsTask().WaitAsync(s_timeout));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Empty(_requests);
        Assert.Same(pending, GetParser(connection).PendingTransaction);
    }

    /// <summary>
    /// Ensures a synchronous BEGIN is rejected too while an asynchronous one waits for its answer.
    /// </summary>
    [Fact]
    public async Task BeginTransaction_OtherBeginPending_ThrowsAndKeepsPendingTransaction()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        SqlInternalTransaction pending = SetPendingTransaction(connection);

        // Act
        Exception? exception = Record.Exception(() => connection.BeginTransaction());

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Empty(_requests);
        Assert.Same(pending, GetParser(connection).PendingTransaction);
    }

    /// <summary>
    /// Ensures a COMMIT does not report success when the connection breaks before its answer is
    /// read. The parser skips the answer then, so nobody knows whether the server committed. With
    /// MARS, a fatal error of another session breaks the connection like this.
    /// </summary>
    [Fact]
    public async Task CommitAsync_ConnectionBreaksBeforeAnswer_Throws()
    {
        // Arrange
        using SqlConnection connection = await OpenAsync();
        DbTransaction transaction = await connection.BeginTransactionAsync();
        _answer.Reset();

        // Act
        Task commit = transaction.CommitAsync();
        GetParser(connection).State = TdsParserState.Broken;
        _answer.Set();
        Exception? exception = await Record.ExceptionAsync(() => commit.WaitAsync(s_timeout));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    /// <summary>
    /// Ensures a transaction is rolled back when its BEGIN timed out and the server still began it.
    /// The late answer has to find the pending transaction, or the connection takes it for one that
    /// T-SQL started, and leaves it open.
    /// </summary>
    [Fact]
    public async Task BeginTransactionAsync_AnswerAfterTimeout_RollsBackWhenConnectionCloses()
    {
        // Arrange
        SqlConnection connection = await OpenAsync(connectTimeout: 1);
        _answer.Reset();

        // Act
        Task<DbTransaction> begin = connection.BeginTransactionAsync().AsTask();
        // Later than the timeout, and before the client gives up waiting for the server
        await Task.Delay(TimeSpan.FromSeconds(2));
        _answer.Set();
        Exception? exception = await Record.ExceptionAsync(() => begin.WaitAsync(s_timeout));
        connection.Close();

        // Assert
        Assert.Equal(-2, Assert.IsType<SqlException>(exception).Number);
        Assert.Equal(
            [TDSTransactionManagerRequestType.Begin, TDSTransactionManagerRequestType.Rollback],
            _requests);
    }

    /// <summary>
    /// Ensures COMMIT fails with a clear error when another thread closes the connection after the
    /// transaction was found usable, and before the internal transaction is asked to commit.
    /// </summary>
    [Fact]
    public async Task CommitAsync_ConnectionClosedBeforeInternalCommit_ThrowsInvalidOperation()
    {
        // Arrange
        SqlConnection connection = await OpenAsync();
        SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        SqlInternalTransaction internalTransaction = transaction.InternalTransaction;
        connection.Close();

        // Act
        Exception? exception = await Record.ExceptionAsync(internalTransaction.CommitAsync);

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    /// <summary>Acts like a BEGIN that was sent and not answered yet.</summary>
    /// <param name="connection">The open connection.</param>
    /// <returns>The pending transaction.</returns>
    private static SqlInternalTransaction SetPendingTransaction(SqlConnection connection)
    {
        SqlInternalTransaction pending = new(
            (SqlConnectionInternal)connection.InnerConnection,
            TransactionType.LocalFromAPI,
            outerTransaction: null);
        GetParser(connection).PendingTransaction = pending;
        return pending;
    }

    private static TdsParser GetParser(SqlConnection connection) =>
        ((SqlConnectionInternal)connection.InnerConnection).Parser;

    /// <summary>Opens a connection to the simulated server.</summary>
    /// <param name="connectTimeout">
    /// Timeout in seconds, which also limits transaction requests.
    /// </param>
    /// <returns>The open connection.</returns>
    private async Task<SqlConnection> OpenAsync(int connectTimeout = 30)
    {
        SqlConnection connection = new(
            new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{_server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                ConnectTimeout = connectTimeout,
                Pooling = false,
            }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}

#endif
