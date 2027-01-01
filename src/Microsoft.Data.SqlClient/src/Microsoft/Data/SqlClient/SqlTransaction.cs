// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Diagnostics;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
#if NETFRAMEWORK
using System.Runtime.CompilerServices;
#endif

namespace Microsoft.Data.SqlClient
{
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/SqlTransaction/*' />
    public sealed class SqlTransaction : DbTransaction
    {
        private static readonly SqlDiagnosticListener s_diagnosticListener = new();

        private static int s_objectTypeCount; // EventSource Counter

        private readonly SqlConnection _connection;
        private readonly IsolationLevel _isolationLevel;
        private bool _isFromApi;

        internal SqlTransaction(
            SqlConnectionInternal internalConnection,
            SqlConnection con,
            IsolationLevel iso,
            SqlInternalTransaction internalTransaction)
        {
            #if NETFRAMEWORK
            SqlConnection.VerifyExecutePermission();
            #endif
            _isolationLevel = iso;
            _connection = con;

            if (internalTransaction == null)
            {
                InternalTransaction = new SqlInternalTransaction(
                    internalConnection,
                    TransactionType.LocalFromAPI,
                    this);
            }
            else
            {
                Debug.Assert(internalConnection.CurrentTransaction == internalTransaction,
                    "Unexpected Parser.CurrentTransaction state!");
                InternalTransaction = internalTransaction;
                InternalTransaction.InitParent(this);
            }
        }

        #region Properties

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Connection/*' />
        public new SqlConnection Connection => IsZombied ? null : _connection;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/IsolationLevel/*' />
        public override IsolationLevel IsolationLevel
        {
            get
            {
                ZombieCheck();
                return _isolationLevel;
            }
        }

        internal SqlInternalTransaction InternalTransaction { get; private set; }

        internal bool IsZombied => InternalTransaction == null || InternalTransaction.IsCompleted;

        internal int ObjectId { get; } = Interlocked.Increment(ref s_objectTypeCount);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/DbConnection/*' />
        protected override DbConnection DbConnection => Connection;

        private bool IsPartialZombie => InternalTransaction?.IsCompleted == true;

        private SqlStatistics Statistics => _connection?.StatisticsEnabled == true ? _connection.Statistics : null;

        #endregion

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Commit/*' />
        public override void Commit()
        {
            using DiagnosticTransactionScope diagnosticScope = s_diagnosticListener.CreateTransactionCommitScope(
                _isolationLevel,
                _connection,
                InternalTransaction);

            ZombieCheck();

            using (SqlClientEventScope.Create("SqlTransaction.Commit | API | Object Id {0}", ObjectId))
            {
                SqlStatistics statistics = null;

                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlTransaction.Commit | API | Correlation | Object Id {0}, Activity Id {1}, Client Connection Id {2}",
                    ObjectId,
                    ActivityCorrelator.Current,
                    Connection?.ClientConnectionId);

                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    _isFromApi = true;

                    InternalTransaction.Commit();
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                catch (SqlException ex)
                {
                    diagnosticScope.SetException(ex);

                    // GitHub Issue #130 - When a timeout exception has occurred on transaction completion request,
                    // this connection may not be in reusable state.
                    // We will abort this connection and make sure it does not go back to the pool.
                    if (ex.InnerException is Win32Exception innerException && innerException.NativeErrorCode == TdsEnums.SNI_WAIT_TIMEOUT)
                    {
                        _connection.Abort(ex);
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    diagnosticScope.SetException(ex);
                    throw;
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                    _isFromApi = false;
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/DisposeDisposing/*' />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (!IsZombied && !IsPartialZombie)
                {
                    InternalTransaction.Dispose();
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
            }

            base.Dispose(disposing);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Rollback2/*' />
        public override void Rollback()
        {
            using DiagnosticTransactionScope diagnosticScope = s_diagnosticListener.CreateTransactionRollbackScope(
                _isolationLevel,
                _connection,
                InternalTransaction,
                transactionName: null);

            if (IsPartialZombie)
            {
                // Put something in the trace in case a customer has an issue
                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                    "SqlTransaction.Rollback | ADV | Object Id {0}, partial zombie no rollback required",
                    ObjectId);

                InternalTransaction = null; // Complete the deferred zombification.
            }
            else
            {
                ZombieCheck();

                SqlStatistics statistics = null;
                using (SqlClientEventScope.Create("SqlTransaction.Rollback | API | Object Id {0}", ObjectId))
                {
                    SqlClientEventSource.Log.TryCorrelationTraceEvent(
                        "SqlTransaction.Rollback | API | Correlation | Object Id {0}, ActivityID {1}, Client Connection Id {2}",
                        ObjectId,
                        ActivityCorrelator.Current,
                        Connection?.ClientConnectionId);

                    try
                    {

                        statistics = SqlStatistics.StartTimer(Statistics);

                        _isFromApi = true;
                        InternalTransaction.Rollback();
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)
                    catch (Exception ex)
                    {
                        diagnosticScope.SetException(ex);
                        throw;
                    }
                    finally
                    {
                        SqlStatistics.StopTimer(statistics);
                        _isFromApi = false;
                    }
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/RollbackTransactionName/*' />
        #if NET
        public override void Rollback(string transactionName)
        #else
        public void Rollback(string transactionName)
        #endif
        {
            using DiagnosticTransactionScope diagnosticScope = s_diagnosticListener.CreateTransactionRollbackScope(
                _isolationLevel,
                _connection,
                InternalTransaction,
                transactionName);

            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand(); // MDAC 81476
            #endif

            ZombieCheck();

            var eventScopeEnter = SqlClientEventScope.Create(SqlClientEventSource.Log.TryScopeEnterEvent(
                "SqlTransaction.Rollback | API | Object Id {0}, Transaction Name='{1}', ActivityID {2}, Client Connection Id {3}",
                ObjectId,
                transactionName,
                ActivityCorrelator.Current,
                Connection?.ClientConnectionId));
            using (eventScopeEnter)
            {
                SqlStatistics statistics = null;
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    _isFromApi = true;
                    InternalTransaction.Rollback(transactionName);
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                catch (Exception ex)
                {
                    diagnosticScope.SetException(ex);
                    throw;
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                    _isFromApi = false;
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Save/*' />
        #if NET
        public override void Save(string savePointName)
        #else
        public void Save(string savePointName)
        #endif
        {
            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand(); // MDAC 81476
            #endif

            ZombieCheck();

            SqlStatistics statistics = null;
            using (SqlClientEventScope.Create("SqlTransaction.Save | API | Object Id {0} | Save Point Name '{1}'", ObjectId, savePointName))
            {
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    InternalTransaction.Save(savePointName);
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        #if NET
        #nullable enable
        // A request that was sent is never cancelled, because nobody could tell then what became of
        // the transaction.
        //
        // DiagnosticTransactionScope and SqlClientEventScope are ref structs and can not be used
        // across an await, so these methods write the events themselves. Scopes of asynchronous
        // calls overlap: {{0}} adds the ID of the scope to its text, to match it with its exit
        // event. The text is formatted twice, so it must not contain names, which can have braces.

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/CommitAsync/*' />
        public override async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZombieCheck();

            SqlInternalTransaction transaction = InternalTransaction;
            Guid operationId = s_diagnosticListener.WriteTransactionCommitBefore(
                _isolationLevel,
                _connection,
                transaction);
            long scopeId = SqlClientEventSource.Log.TryScopeEnterEvent(
                "SqlTransaction.CommitAsync | API | Object Id {0}, Scope {{0}}",
                ObjectId);
            SqlClientEventSource.Log.TryCorrelationTraceEvent(
                "SqlTransaction.CommitAsync | API | Correlation | Object Id {0}, Activity Id {1}, Client Connection Id {2}",
                ObjectId,
                ActivityCorrelator.Current,
                _connection.ClientConnectionId);
            try
            {
                await ExecuteFromApiAsync(transaction.CommitAsync).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                s_diagnosticListener.WriteTransactionCommitError(
                    operationId,
                    _isolationLevel,
                    _connection,
                    transaction,
                    ex);

                // GitHub Issue #130 - When a timeout exception has occurred on transaction
                // completion request, this connection may not be in reusable state. We will abort
                // this connection and make sure it does not go back to the pool.
                if (ex.InnerException is Win32Exception innerException &&
                    innerException.NativeErrorCode == TdsEnums.SNI_WAIT_TIMEOUT)
                {
                    _connection.Abort(ex);
                }

                throw;
            }
            finally
            {
                SqlClientEventSource.Log.TryScopeLeaveEvent(scopeId);
            }

            s_diagnosticListener.WriteTransactionCommitAfter(
                operationId,
                _isolationLevel,
                _connection,
                transaction);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/RollbackAsync/*' />
        public override Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            if (!IsPartialZombie)
            {
                return RollbackAsync(
                    name: null,
                    static (transaction, _) => transaction.RollbackAsync(),
                    cancellationToken);
            }

            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                "SqlTransaction.RollbackAsync | ADV | Object Id {0}, partial zombie no rollback required",
                ObjectId);

            InternalTransaction = null; // Complete the deferred zombification.
            return Task.CompletedTask;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/RollbackAsyncSavepointName/*' />
        public override Task RollbackAsync(
            string savepointName,
            CancellationToken cancellationToken = default) =>
            RollbackAsync(
                savepointName,
                static (transaction, name) => transaction.RollbackAsync(name),
                cancellationToken);

        private async Task RollbackAsync(
            string? name,
            Func<SqlInternalTransaction, string?, Task> rollback,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZombieCheck();

            SqlInternalTransaction transaction = InternalTransaction;
            Guid operationId = s_diagnosticListener.WriteTransactionRollbackBefore(
                _isolationLevel,
                _connection,
                transaction,
                name);
            long scopeId = SqlClientEventSource.Log.TryScopeEnterEvent(
                "SqlTransaction.RollbackAsync | API | Object Id {0}, Scope {{0}}",
                ObjectId);
            SqlClientEventSource.Log.TryCorrelationTraceEvent(
                "SqlTransaction.RollbackAsync | API | Correlation | Object Id {0}, Activity Id {1}, Client Connection Id {2}",
                ObjectId,
                ActivityCorrelator.Current,
                _connection.ClientConnectionId);
            try
            {
                await ExecuteFromApiAsync(() => rollback(transaction, name)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                s_diagnosticListener.WriteTransactionRollbackError(
                    operationId,
                    _isolationLevel,
                    _connection,
                    transaction,
                    ex,
                    name);
                throw;
            }
            finally
            {
                SqlClientEventSource.Log.TryScopeLeaveEvent(scopeId);
            }

            s_diagnosticListener.WriteTransactionRollbackAfter(
                operationId,
                _isolationLevel,
                _connection,
                transaction,
                name);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/SaveAsync/*' />
        public override async Task SaveAsync(
            string savepointName,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZombieCheck();
            long scopeId = SqlClientEventSource.Log.TryScopeEnterEvent(
                "SqlTransaction.SaveAsync | API | Object Id {0}, Scope {{0}}",
                ObjectId);
            SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
            try
            {
                await InternalTransaction.SaveAsync(savepointName).ConfigureAwait(false);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                SqlClientEventSource.Log.TryScopeLeaveEvent(scopeId);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/DisposeAsync/*' />
        public override async ValueTask DisposeAsync()
        {
            if (!IsZombied && !IsPartialZombie)
            {
                await InternalTransaction.DisposeAsync().ConfigureAwait(false);
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }

        private async Task ExecuteFromApiAsync(Func<Task> request)
        {
            SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
            _isFromApi = true;
            try
            {
                await request().ConfigureAwait(false);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
            }
        }
        #nullable disable
        #endif

        internal void Zombie()
        {
            // When completion occurs outside the transaction API, retain the completed internal
            // transaction so the next parameterless Rollback can succeed without another request.
            // API-initiated completion or a closed connection can clear the reference immediately.
            if (_connection.InnerConnection is SqlConnectionInternal && !_isFromApi)
            {
                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                    "SqlTransaction.Zombie | ADV | Object Id {0} yukon deferred zombie",
                    ObjectId);
            }
            else
            {
                // Complete zombification immediately.
                InternalTransaction = null;
            }
        }

        private void ZombieCheck()
        {
            // If this transaction has been completed, throw exception since it is unusable.
            if (IsZombied)
            {
                if (IsPartialZombie)
                {
                    // Clear the completed transaction before reporting that it is unusable.
                    InternalTransaction = null;
                }

                throw ADP.TransactionZombied(this);
            }
        }
    }
}
