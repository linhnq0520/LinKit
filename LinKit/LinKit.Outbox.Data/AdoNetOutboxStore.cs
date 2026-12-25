using System.Data;
using System.Data.Common;
using System.Globalization;
using LinKit.Data;
using LinKit.Outbox;
using Microsoft.Extensions.Options;

namespace LinKit.Outbox.Data;

/// <summary>
/// ADO.NET outbox store that persists messages in a single table and claims batches per database dialect.
/// </summary>
/// <remarks>
/// The table layout and the claim strategy are both driven by <see cref="DatabaseDialect"/>. PostgreSQL uses
/// <c>FOR UPDATE SKIP LOCKED</c> with <c>RETURNING</c>, SQL Server uses <c>READPAST</c> with <c>OUTPUT</c>, and MySQL uses
/// <c>SKIP LOCKED</c> with a follow-up update; SQLite and Oracle fall back to a transactional select-then-lock that assumes a
/// single writer. <see cref="EnsureSchemaAsync"/> is idempotent and also upgrades tables created before the
/// <c>Status</c> column existed.
/// </remarks>
public sealed class AdoNetOutboxStore : IOutboxStore, IAdoNetSchemaStore
{
    private static readonly string[] Columns =
    {
        "Id",
        "MessageType",
        "Payload",
        "Headers",
        "CreatedAtUtc",
        "ProcessedAtUtc",
        "RetryCount",
        "LastError",
        "LockedUntilUtc",
        "LockOwner",
        "NextAttemptAtUtc",
        "Status",
    };

    private readonly IDbConnectionFactory _factory;
    private readonly IUnitOfWork _unitOfWork;
    private readonly OutboxOptions _options;
    private readonly DatabaseDialect _dialect;
    private readonly TimeProvider _time;

    /// <summary>Creates the store for the dialect of the supplied connection factory.</summary>
    /// <param name="factory">Connection factory; its dialect selects the SQL syntax.</param>
    /// <param name="unitOfWork">Unit of work that decides whether writes join an ambient transaction.</param>
    /// <param name="options">Retry budget and polling settings, validated on construction.</param>
    /// <param name="timeProvider">Clock used for leases and scheduling; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The options are invalid.</exception>
    public AdoNetOutboxStore(
        IDbConnectionFactory factory,
        IUnitOfWork unitOfWork,
        OutboxOptions options,
        TimeProvider? timeProvider = null
    )
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _dialect = factory.Dialect;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Creates the store from the options registered in the container.</summary>
    /// <param name="factory">Connection factory; its dialect selects the SQL syntax.</param>
    /// <param name="unitOfWork">Unit of work that decides whether writes join an ambient transaction.</param>
    /// <param name="options">Retry budget and polling settings.</param>
    /// <param name="timeProvider">Clock used for leases and scheduling; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The options are invalid.</exception>
    public AdoNetOutboxStore(
        IDbConnectionFactory factory,
        IUnitOfWork unitOfWork,
        IOptions<OutboxOptions> options,
        TimeProvider? timeProvider = null
    )
        : this(
            factory,
            unitOfWork,
            (options ?? throw new ArgumentNullException(nameof(options))).Value,
            timeProvider
        ) { }

    /// <summary>
    /// Creates the outbox table and its pending index when they are missing, and adds the <c>Status</c> column to tables
    /// created by an earlier version.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the DDL statements.</param>
    /// <returns>A task that completes when the schema is ready.</returns>
    /// <remarks>
    /// MySQL has no <c>CREATE INDEX IF NOT EXISTS</c>, so the index is created only after a lookup in
    /// <c>information_schema.statistics</c>. Safe to call on every application start.
    /// </remarks>
    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        var dateType = AdoNetStoreSupport.GetDateTimeType(_dialect);
        var textType = AdoNetStoreSupport.GetTextType(_dialect);
        var idType = AdoNetStoreSupport.GetStringType(_dialect, 36);
        var columns = string.Join(
            ", ",
            $"{Q("Id")} {idType} NOT NULL PRIMARY KEY",
            $"{Q("MessageType")} {AdoNetStoreSupport.GetStringType(_dialect, 512)} NOT NULL",
            $"{Q("Payload")} {textType} NOT NULL",
            $"{Q("Headers")} {textType} NULL",
            $"{Q("CreatedAtUtc")} {dateType} NOT NULL",
            $"{Q("ProcessedAtUtc")} {dateType} NULL",
            $"{Q("RetryCount")} INTEGER NOT NULL",
            $"{Q("LastError")} {textType} NULL",
            $"{Q("LockedUntilUtc")} {dateType} NULL",
            $"{Q("LockOwner")} {idType} NULL",
            $"{Q("NextAttemptAtUtc")} {dateType} NULL",
            $"{Q("Status")} INTEGER NOT NULL DEFAULT {(int)OutboxMessageStatus.Pending}"
        );
        var indexColumns = string.Join(
            ", ",
            Q("Status"),
            Q("NextAttemptAtUtc"),
            Q("LockedUntilUtc"),
            Q("CreatedAtUtc")
        );

        await using var connection = await AdoNetStoreSupport
            .OpenIndependentConnectionAsync(_factory, cancellationToken)
            .ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = AdoNetStoreSupport.CreateTableSql(
            _dialect,
            AdoNetStoreSupport.OutboxTable,
            columns
        );
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Upgrade tables created before the explicit status column existed; CREATE TABLE IF NOT EXISTS is a no-op there.
        await EnsureStatusColumnAsync(connection, cancellationToken).ConfigureAwait(false);

        if (_dialect == DatabaseDialect.MySql)
        {
            await EnsureMySqlIndexAsync(
                    connection,
                    null,
                    AdoNetStoreSupport.OutboxTable,
                    "IX_LinKitOutbox_Pending",
                    indexColumns,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            command.CommandText = AdoNetStoreSupport.CreateIndexSql(
                _dialect,
                "IX_LinKitOutbox_Pending",
                AdoNetStoreSupport.OutboxTable,
                indexColumns
            );
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureStatusColumnAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        // Columns added after the first release. Each is probed instead of relying on an error code, and the ALTER is
        // skipped when the column is already present, which keeps this safe to run on every start.
        await EnsureOptionalColumnAsync(
                connection,
                "Status",
                $"INTEGER NOT NULL DEFAULT {(int)OutboxMessageStatus.Pending}",
                cancellationToken
            )
            .ConfigureAwait(false);

        await EnsureOptionalColumnAsync(
                connection,
                "LockOwner",
                $"{AdoNetStoreSupport.GetStringType(_dialect, 36)} NULL",
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task EnsureOptionalColumnAsync(
        DbConnection connection,
        string columnName,
        string definition,
        CancellationToken cancellationToken
    )
    {
        string table = AdoNetStoreSupport.Quote(_dialect, AdoNetStoreSupport.OutboxTable);
        await using var probe = connection.CreateCommand();
        probe.CommandText = $"SELECT {Q(columnName)} FROM {table} WHERE 1 = 0";
        try
        {
            await probe.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (DbException)
        {
            // Column is missing on a table created by an earlier version.
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD {Q(columnName)} {definition}";
        await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts every supplied message in a single transaction, validating the required fields first.
    /// </summary>
    /// <param name="messages">Messages to persist; an empty sequence is a no-op.</param>
    /// <param name="cancellationToken">Token used to cancel the insert.</param>
    /// <returns>A task that completes when the batch has been committed.</returns>
    /// <exception cref="ArgumentNullException">The sequence or one of its items is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A message has an empty id, type or payload.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A message has a negative retry count.</exception>
    public async Task SaveAsync(
        IEnumerable<IOutboxMessage> messages,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(messages);
        var materialized = messages.ToArray();
        if (materialized.Length == 0)
            return;
        foreach (var message in materialized)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (message.Id == Guid.Empty)
                throw new ArgumentException(
                    "Outbox message ID must not be empty.",
                    nameof(messages)
                );
            ArgumentException.ThrowIfNullOrWhiteSpace(message.MessageType);
            ArgumentNullException.ThrowIfNull(message.Payload);
            if (message.RetryCount < 0)
                throw new ArgumentOutOfRangeException(
                    nameof(messages),
                    "Outbox retry count cannot be negative."
                );
        }

        await AdoNetStoreSupport
            .WithTransactionAsync(
                _factory,
                _unitOfWork,
                async (connection, transaction) =>
                {
                    foreach (var message in materialized)
                    {
                        await using var command = connection.CreateCommand();
                        command.Transaction = transaction;
                        command.CommandText =
                            $"INSERT INTO {AdoNetStoreSupport.Quote(_dialect, AdoNetStoreSupport.OutboxTable)} "
                            + $"({string.Join(", ", Columns.Select(Q))}) "
                            + $"VALUES ({P("id")}, {P("messageType")}, {P("payload")}, {P("headers")}, {P("createdAtUtc")}, {P("processedAtUtc")}, {P("retryCount")}, {P("lastError")}, {P("lockedUntilUtc")}, {P("lockOwner")}, {P("nextAttemptAtUtc")}, {P("status")})";
                        Add(command, "id", message.Id.ToString("D"));
                        Add(command, "messageType", message.MessageType);
                        Add(command, "payload", message.Payload);
                        Add(
                            command,
                            "headers",
                            AdoNetStoreSupport.SerializeHeaders(message.Headers)
                        );
                        Add(
                            command,
                            "createdAtUtc",
                            AdoNetStoreSupport.NormalizeUtc(message.CreatedAtUtc),
                            DbType.DateTime
                        );
                        Add(
                            command,
                            "processedAtUtc",
                            message.ProcessedAtUtc.HasValue
                                ? AdoNetStoreSupport.NormalizeUtc(message.ProcessedAtUtc.Value)
                                : null,
                            DbType.DateTime
                        );
                        Add(command, "retryCount", message.RetryCount);
                        Add(command, "lastError", message.LastError, DbType.String);
                        Add(
                            command,
                            "lockedUntilUtc",
                            message is OutboxMessage concrete && concrete.LockedUntilUtc.HasValue
                                ? AdoNetStoreSupport.NormalizeUtc(concrete.LockedUntilUtc.Value)
                                : null,
                            DbType.DateTime
                        );
                        Add(
                            command,
                            "lockOwner",
                            message is OutboxMessage withOwner ? withOwner.LockOwner : null,
                            DbType.String
                        );
                        Add(
                            command,
                            "nextAttemptAtUtc",
                            message is OutboxMessage withSchedule
                            && withSchedule.NextAttemptAtUtc.HasValue
                                ? AdoNetStoreSupport.NormalizeUtc(
                                    withSchedule.NextAttemptAtUtc.Value
                                )
                                : null,
                            DbType.DateTime
                        );
                        Add(command, "status", (int)message.Status);
                        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Inserts a single message; equivalent to a batch of one.</summary>
    /// <param name="message">Message to persist.</param>
    /// <param name="cancellationToken">Token used to cancel the insert.</param>
    /// <returns>A task that completes when the message has been committed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    public Task SaveMessageAsync(
        IOutboxMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        return SaveAsync(new[] { message }, cancellationToken);
    }

    /// <summary>Reads claimable messages without locking them, oldest first.</summary>
    /// <param name="batchSize">Maximum number of rows to return.</param>
    /// <param name="cancellationToken">Token used to cancel the query.</param>
    /// <returns>Messages that are pending or whose lease has expired.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is not positive.</exception>
    /// <remarks>
    /// Diagnostics only: two readers can observe the same row. Use <see cref="ClaimPendingAsync"/> to publish.
    /// </remarks>
    public async Task<IReadOnlyList<IOutboxMessage>> GetPendingAsync(
        int batchSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        if (batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        await using var session = await AdoNetStoreSupport
            .OpenAsync(_factory, _unitOfWork, cancellationToken)
            .ConfigureAwait(false);
        await using var command = session.Connection.CreateCommand();
        command.Transaction = session.Transaction;
        command.CommandText = BuildPendingSelect(batchSize);
        AddPendingParameters(command, _time.GetUtcNow().UtcDateTime);
        var messages = new List<IOutboxMessage>();
        await using var reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            messages.Add(ReadMessage(reader));
        return messages;
    }

    /// <summary>Reads messages whose retry budget is exhausted, oldest first.</summary>
    /// <param name="batchSize">Maximum number of rows to return.</param>
    /// <param name="cancellationToken">Token used to cancel the query.</param>
    /// <returns>Messages in the <see cref="OutboxMessageStatus.DeadLettered"/> state.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is not positive.</exception>
    public async Task<IReadOnlyList<IOutboxMessage>> GetDeadLetteredAsync(
        int batchSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        if (batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        await using var session = await AdoNetStoreSupport
            .OpenAsync(_factory, _unitOfWork, cancellationToken)
            .ConfigureAwait(false);
        await using var command = session.Connection.CreateCommand();
        command.Transaction = session.Transaction;
        string select =
            _dialect == DatabaseDialect.SqlServer
                ? $"SELECT TOP ({batchSize}) {SelectColumns()} FROM {Table} WHERE {Q("Status")} = {(int)OutboxMessageStatus.DeadLettered} "
                    + $"ORDER BY {Q("CreatedAtUtc")} ASC"
                : $"SELECT {SelectColumns()} FROM {Table} WHERE {Q("Status")} = {(int)OutboxMessageStatus.DeadLettered} "
                    + $"ORDER BY {Q("CreatedAtUtc")} ASC {LimitClause(batchSize)}";
        command.CommandText = select;
        var messages = new List<IOutboxMessage>();
        await using var reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            messages.Add(ReadMessage(reader));
        return messages;
    }

    /// <summary>
    /// Claims a batch atomically. PostgreSQL, SQL Server and MySQL use a single lock-and-return statement so two
    /// publisher instances can never receive the same message; SQLite and Oracle keep the two-step
    /// select-then-lock inside one transaction and therefore assume a single writer per table.
    /// </summary>
    public Task<IReadOnlyList<IOutboxMessage>> ClaimPendingAsync(
        int batchSize,
        TimeSpan lease,
        CancellationToken cancellationToken = default
    )
    {
        if (batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        if (lease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lease));

        return _dialect switch
        {
            DatabaseDialect.PostgreSql => ClaimWithReturningAsync(
                batchSize,
                lease,
                cancellationToken
            ),
            DatabaseDialect.SqlServer => ClaimWithOutputAsync(batchSize, lease, cancellationToken),
            DatabaseDialect.MySql => ClaimWithSkipLockedAsync(batchSize, lease, cancellationToken),
            _ => ClaimWithTransactionAsync(batchSize, lease, cancellationToken),
        };
    }

    private async Task<IReadOnlyList<IOutboxMessage>> ClaimWithReturningAsync(
        int batchSize,
        TimeSpan lease,
        CancellationToken cancellationToken
    )
    {
        string owner = Guid.NewGuid().ToString("N");
        var claimed = new List<IOutboxMessage>();
        await AdoNetStoreSupport
            .WithTransactionAsync(
                _factory,
                _unitOfWork,
                async (connection, transaction) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText =
                        $"UPDATE {Table} SET {Q("LockedUntilUtc")} = {P("lockedUntilUtc")}, {Q("LockOwner")} = {P("lockOwner")}, {Q("Status")} = {(int)OutboxMessageStatus.Processing} "
                        + $"WHERE {Q("Id")} IN (SELECT {Q("Id")} FROM {Table} WHERE {PendingPredicate()} "
                        + $"ORDER BY {Q("CreatedAtUtc")} ASC LIMIT {batchSize} FOR UPDATE SKIP LOCKED) "
                        + $"RETURNING {SelectColumns()}";
                    var now = _time.GetUtcNow().UtcDateTime;
                    Add(command, "lockedUntilUtc", now + lease, DbType.DateTime);
                    Add(command, "lockOwner", owner, DbType.String);
                    AddPendingParameters(command, now);
                    await using var reader = await command
                        .ExecuteReaderAsync(cancellationToken)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        claimed.Add(ReadMessage(reader));
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        // UPDATE ... RETURNING does not guarantee row order matches the subquery ORDER BY; restore FIFO order.
        claimed.Sort(static (a, b) => a.CreatedAtUtc.CompareTo(b.CreatedAtUtc));
        return claimed;
    }

    private async Task<IReadOnlyList<IOutboxMessage>> ClaimWithOutputAsync(
        int batchSize,
        TimeSpan lease,
        CancellationToken cancellationToken
    )
    {
        var output = string.Join(", ", Columns.Select(column => $"INSERTED.{Q(column)}"));
        string owner = Guid.NewGuid().ToString("N");
        var claimed = new List<IOutboxMessage>();
        await AdoNetStoreSupport
            .WithTransactionAsync(
                _factory,
                _unitOfWork,
                async (connection, transaction) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    // Order inside the CTE: UPDATE TOP without ORDER BY claims arbitrary rows and can starve the
                    // oldest messages under load.
                    command.CommandText =
                        $"WITH pending AS (SELECT TOP ({batchSize}) * FROM {Table} WITH (ROWLOCK, READPAST) "
                        + $"WHERE {PendingPredicate()} ORDER BY {Q("CreatedAtUtc")} ASC) "
                        + $"UPDATE pending SET {Q("LockedUntilUtc")} = {P("lockedUntilUtc")}, {Q("LockOwner")} = {P("lockOwner")}, {Q("Status")} = {(int)OutboxMessageStatus.Processing} "
                        + $"OUTPUT {output}";
                    var now = _time.GetUtcNow().UtcDateTime;
                    Add(command, "lockedUntilUtc", now + lease, DbType.DateTime);
                    Add(command, "lockOwner", owner, DbType.String);
                    AddPendingParameters(command, now);
                    await using var reader = await command
                        .ExecuteReaderAsync(cancellationToken)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        claimed.Add(ReadMessage(reader));
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        // UPDATE ... OUTPUT does not guarantee row order matches the CTE ORDER BY; restore FIFO order.
        claimed.Sort(static (a, b) => a.CreatedAtUtc.CompareTo(b.CreatedAtUtc));
        return claimed;
    }

    private async Task<IReadOnlyList<IOutboxMessage>> ClaimWithSkipLockedAsync(
        int batchSize,
        TimeSpan lease,
        CancellationToken cancellationToken
    )
    {
        string owner = Guid.NewGuid().ToString("N");
        var claimed = new List<OutboxMessage>();
        await AdoNetStoreSupport
            .WithTransactionAsync(
                _factory,
                _unitOfWork,
                async (connection, transaction) =>
                {
                    var now = _time.GetUtcNow().UtcDateTime;
                    await using (var select = connection.CreateCommand())
                    {
                        select.Transaction = transaction;
                        select.CommandText =
                            $"SELECT {SelectColumns()} FROM {Table} WHERE {PendingPredicate()} "
                            + $"ORDER BY {Q("CreatedAtUtc")} ASC LIMIT {batchSize} FOR UPDATE SKIP LOCKED";
                        AddPendingParameters(select, now);
                        await using var reader = await select
                            .ExecuteReaderAsync(cancellationToken)
                            .ConfigureAwait(false);
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            claimed.Add(ReadMessage(reader));
                    }

                    if (claimed.Count == 0)
                        return;

                    var names = new List<string>(claimed.Count);
                    await using var update = connection.CreateCommand();
                    update.Transaction = transaction;
                    for (var index = 0; index < claimed.Count; index++)
                    {
                        var name = "id" + index.ToString(CultureInfo.InvariantCulture);
                        names.Add(P(name));
                        Add(update, name, claimed[index].Id.ToString("D"));
                    }
                    update.CommandText =
                        $"UPDATE {Table} SET {Q("LockedUntilUtc")} = {P("lockedUntilUtc")}, {Q("LockOwner")} = {P("lockOwner")}, {Q("Status")} = {(int)OutboxMessageStatus.Processing} "
                        + $"WHERE {Q("Id")} IN ({string.Join(", ", names)})";
                    Add(update, "lockedUntilUtc", now + lease, DbType.DateTime);
                    Add(update, "lockOwner", owner, DbType.String);
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                    foreach (var message in claimed)
                    {
                        message.LockedUntilUtc = now + lease;
                        message.LockOwner = owner;
                        message.Status = OutboxMessageStatus.Processing;
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return claimed;
    }

    /// <summary>
    /// Fallback for SQLite and Oracle, where <c>SKIP LOCKED</c> is unavailable. The select and the per-row lock run in
    /// one transaction, so correctness depends on a single writer against the outbox table.
    /// </summary>
    private async Task<IReadOnlyList<IOutboxMessage>> ClaimWithTransactionAsync(
        int batchSize,
        TimeSpan lease,
        CancellationToken cancellationToken
    )
    {
        string owner = Guid.NewGuid().ToString("N");
        var claimed = new List<IOutboxMessage>();
        await AdoNetStoreSupport
            .WithTransactionAsync(
                _factory,
                _unitOfWork,
                async (connection, transaction) =>
                {
                    await using var select = connection.CreateCommand();
                    select.Transaction = transaction;
                    select.CommandText = BuildPendingSelect(batchSize);
                    var selectionTime = _time.GetUtcNow().UtcDateTime;
                    AddPendingParameters(select, selectionTime);
                    var candidates = new List<OutboxMessage>();
                    await using (
                        var reader = await select
                            .ExecuteReaderAsync(cancellationToken)
                            .ConfigureAwait(false)
                    )
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            candidates.Add(ReadMessage(reader));
                    }

                    var now = _time.GetUtcNow().UtcDateTime;
                    foreach (var message in candidates)
                    {
                        await using var update = connection.CreateCommand();
                        update.Transaction = transaction;
                        update.CommandText =
                            $"UPDATE {Table} SET {Q("LockedUntilUtc")} = {P("lockedUntilUtc")}, {Q("LockOwner")} = {P("lockOwner")}, {Q("Status")} = {(int)OutboxMessageStatus.Processing} "
                            + $"WHERE {Q("Id")} = {P("id")} AND {PendingPredicate()}";
                        Add(update, "lockedUntilUtc", now + lease, DbType.DateTime);
                        Add(update, "lockOwner", owner, DbType.String);
                        Add(update, "id", message.Id.ToString("D"));
                        AddPendingParameters(update, now);
                        if (
                            await update
                                .ExecuteNonQueryAsync(cancellationToken)
                                .ConfigureAwait(false) == 1
                        )
                        {
                            message.LockedUntilUtc = now + lease;
                            message.LockOwner = owner;
                            message.Status = OutboxMessageStatus.Processing;
                            claimed.Add(message);
                        }
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return claimed;
    }

    /// <inheritdoc cref="IOutboxStore.MarkProcessedAsync(Guid, CancellationToken)"/>
    public Task MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        UpdateStatusAsync(
            messageId,
            processed: true,
            error: null,
            nextAttemptAtUtc: null,
            lockOwner: null,
            cancellationToken
        );

    /// <inheritdoc cref="IOutboxStore.MarkProcessedAsync(Guid, string?, CancellationToken)"/>
    public Task MarkProcessedAsync(
        Guid messageId,
        string? lockOwner,
        CancellationToken cancellationToken = default
    ) =>
        UpdateStatusAsync(
            messageId,
            processed: true,
            error: null,
            nextAttemptAtUtc: null,
            lockOwner,
            cancellationToken
        );

    /// <inheritdoc cref="IOutboxStore.MarkFailedAsync(Guid, string, DateTime?, CancellationToken)"/>
    public Task MarkFailedAsync(
        Guid messageId,
        string error,
        DateTime? nextAttemptAtUtc,
        CancellationToken cancellationToken = default
    ) =>
        UpdateStatusAsync(
            messageId,
            processed: false,
            error,
            nextAttemptAtUtc,
            lockOwner: null,
            cancellationToken
        );

    /// <inheritdoc cref="IOutboxStore.MarkFailedAsync(Guid, string, DateTime?, string?, CancellationToken)"/>
    public Task MarkFailedAsync(
        Guid messageId,
        string error,
        DateTime? nextAttemptAtUtc,
        string? lockOwner,
        CancellationToken cancellationToken = default
    ) =>
        UpdateStatusAsync(
            messageId,
            processed: false,
            error,
            nextAttemptAtUtc,
            lockOwner,
            cancellationToken
        );

    private async Task UpdateStatusAsync(
        Guid messageId,
        bool processed,
        string? error,
        DateTime? nextAttemptAtUtc,
        string? lockOwner,
        CancellationToken cancellationToken
    )
    {
        await using var session = await AdoNetStoreSupport
            .OpenAsync(_factory, _unitOfWork, cancellationToken)
            .ConfigureAwait(false);
        await using var command = session.Connection.CreateCommand();
        command.Transaction = session.Transaction;

        // Fencing: a publisher whose lease was reclaimed must not overwrite the new owner's state.
        string where = $"WHERE {Q("Id")} = {P("id")}";
        if (lockOwner is not null)
            where += $" AND {Q("LockOwner")} = {P("lockOwner")}";

        if (processed)
        {
            command.CommandText =
                $"UPDATE {Table} SET {Q("ProcessedAtUtc")} = {P("processedAtUtc")}, {Q("LastError")} = NULL, {Q("LockedUntilUtc")} = NULL, {Q("LockOwner")} = NULL, "
                + $"{Q("Status")} = {(int)OutboxMessageStatus.Processed} {where}";
            // Parameters are added in the exact textual order. ODP.NET binds by position by default, and a mismatch
            // here binds the UUID string into the DateTime column (ORA-01858).
            Add(command, "processedAtUtc", _time.GetUtcNow().UtcDateTime, DbType.DateTime);
            Add(command, "id", messageId.ToString("D"));
            if (lockOwner is not null)
                Add(command, "lockOwner", lockOwner, DbType.String);
        }
        else
        {
            // Dead-letter as soon as the new retry count reaches the budget; the CASE reads the pre-update value.
            command.CommandText =
                $"UPDATE {Table} SET {Q("RetryCount")} = {Q("RetryCount")} + 1, {Q("LastError")} = {P("lastError")}, "
                + $"{Q("NextAttemptAtUtc")} = {P("nextAttemptAtUtc")}, {Q("LockedUntilUtc")} = NULL, {Q("LockOwner")} = NULL, "
                + $"{Q("Status")} = CASE WHEN {Q("RetryCount")} + 1 >= {P("maxRetries")} THEN {(int)OutboxMessageStatus.DeadLettered} ELSE {(int)OutboxMessageStatus.Pending} END "
                + where;
            Add(command, "lastError", error, DbType.String);
            Add(
                command,
                "nextAttemptAtUtc",
                nextAttemptAtUtc.HasValue
                    ? AdoNetStoreSupport.NormalizeUtc(nextAttemptAtUtc.Value)
                    : null,
                DbType.DateTime
            );
            Add(command, "maxRetries", _options.MaxRetries);
            Add(command, "id", messageId.ToString("D"));
            if (lockOwner is not null)
                Add(command, "lockOwner", lockOwner, DbType.String);
        }
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 1)
            return;

        if (lockOwner is not null)
            throw new OutboxLeaseLostException(messageId);

        throw new KeyNotFoundException($"Outbox message '{messageId}' does not exist.");
    }

    /// <inheritdoc/>
    public async Task<int> PurgeProcessedAsync(
        DateTime olderThanUtc,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        string cutoff = AdoNetStoreSupport.ParameterPrefix(_dialect) + "cutoff";
        string processed = ((int)OutboxMessageStatus.Processed).ToString(CultureInfo.InvariantCulture);
        string predicate =
            $"{Q("Status")} = {processed} AND {Q("ProcessedAtUtc")} IS NOT NULL AND {Q("ProcessedAtUtc")} < {cutoff}";
        string sql = _dialect switch
        {
            DatabaseDialect.SqlServer =>
                $"DELETE TOP ({batchSize}) FROM {Table} WHERE {predicate}",
            DatabaseDialect.Oracle =>
                $"DELETE FROM {Table} WHERE {predicate} AND ROWNUM <= {batchSize}",
            DatabaseDialect.MySql =>
                // MySQL rejects LIMIT inside an IN subquery (error 1235) and selecting from the table being deleted
                // (error 1093). DELETE ... LIMIT is supported and keeps the purge bounded.
                $"DELETE FROM {Table} WHERE {predicate} LIMIT {batchSize}",
            _ =>
                $"DELETE FROM {Table} WHERE {Q("Id")} IN (SELECT {Q("Id")} FROM {Table} WHERE {predicate} LIMIT {batchSize})",
        };

        await using var session = await AdoNetStoreSupport
            .OpenAsync(_factory, _unitOfWork, cancellationToken)
            .ConfigureAwait(false);
        await using var command = session.Connection.CreateCommand();
        command.Transaction = session.Transaction;
        command.CommandText = sql;
        Add(command, "cutoff", AdoNetStoreSupport.NormalizeUtc(olderThanUtc), DbType.DateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private string Table => AdoNetStoreSupport.Quote(_dialect, AdoNetStoreSupport.OutboxTable);

    private string SelectColumns() => string.Join(", ", Columns.Select(Q));

    private string LimitClause(int batchSize) =>
        _dialect switch
        {
            DatabaseDialect.SqlServer => string.Empty,
            DatabaseDialect.Oracle => $"FETCH FIRST {batchSize} ROWS ONLY",
            _ => $"LIMIT {batchSize}",
        };

    /// <summary>
    /// Rows a publisher may take: still Pending, or Processing with an expired lease (publisher crash recovery),
    /// never Processed or DeadLettered.
    /// </summary>
    private string PendingPredicate()
    {
        var claimable =
            $"{(int)OutboxMessageStatus.Pending}, {(int)OutboxMessageStatus.Processing}";
        return $"{Q("Status")} IN ({claimable}) AND {Q("RetryCount")} < {P("maxRetries")} "
            + $"AND ({Q("NextAttemptAtUtc")} IS NULL OR {Q("NextAttemptAtUtc")} <= {P("nextAttemptNow")}) "
            + $"AND ({Q("LockedUntilUtc")} IS NULL OR {Q("LockedUntilUtc")} <= {P("leaseNow")})";
    }

    private string BuildPendingSelect(int batchSize)
    {
        var order = $"ORDER BY {Q("CreatedAtUtc")} ASC";
        return _dialect switch
        {
            DatabaseDialect.SqlServer =>
                $"SELECT TOP ({batchSize}) {SelectColumns()} FROM {Table} WHERE {PendingPredicate()} {order}",
            _ =>
                $"SELECT {SelectColumns()} FROM {Table} WHERE {PendingPredicate()} {order} {LimitClause(batchSize)}",
        };
    }

    private void AddPendingParameters(DbCommand command, DateTime now)
    {
        Add(command, "maxRetries", _options.MaxRetries);
        Add(command, "nextAttemptNow", now, DbType.DateTime);
        Add(command, "leaseNow", now, DbType.DateTime);
    }

    private static OutboxMessage ReadMessage(DbDataReader reader) =>
        new()
        {
            Id = Guid.Parse(AdoNetStoreSupport.ReadNullableString(reader, "Id")!),
            MessageType = AdoNetStoreSupport.ReadNullableString(reader, "MessageType")!,
            Payload = AdoNetStoreSupport.ReadNullableString(reader, "Payload")!,
            Headers = AdoNetStoreSupport.DeserializeHeaders(
                AdoNetStoreSupport.ReadNullableString(reader, "Headers")
            ),
            CreatedAtUtc = AdoNetStoreSupport.ReadUtcDateTime(reader, "CreatedAtUtc"),
            ProcessedAtUtc = AdoNetStoreSupport.ReadNullableUtcDateTime(reader, "ProcessedAtUtc"),
            RetryCount = Convert.ToInt32(
                reader.GetValue(reader.GetOrdinal("RetryCount")),
                CultureInfo.InvariantCulture
            ),
            LastError = AdoNetStoreSupport.ReadNullableString(reader, "LastError"),
            LockedUntilUtc = AdoNetStoreSupport.ReadNullableUtcDateTime(reader, "LockedUntilUtc"),
            LockOwner = AdoNetStoreSupport.ReadNullableString(reader, "LockOwner"),
            NextAttemptAtUtc = AdoNetStoreSupport.ReadNullableUtcDateTime(
                reader,
                "NextAttemptAtUtc"
            ),
            Status = ReadStatus(reader),
        };

    private static OutboxMessageStatus ReadStatus(DbDataReader reader)
    {
        var ordinal = reader.GetOrdinal("Status");
        return reader.IsDBNull(ordinal)
            ? OutboxMessageStatus.Pending
            : (OutboxMessageStatus)
                Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private async Task EnsureMySqlIndexAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string tableName,
        string indexName,
        string columns,
        CancellationToken cancellationToken
    )
    {
        await using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText =
            "SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = DATABASE() AND table_name = @tableName AND index_name = @indexName";
        Add(check, "tableName", tableName);
        Add(check, "indexName", indexName);
        if (
            Convert.ToInt64(
                await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture
            ) == 0
        )
        {
            await using var create = connection.CreateCommand();
            create.Transaction = transaction;
            create.CommandText = AdoNetStoreSupport.CreateIndexSql(
                _dialect,
                indexName,
                tableName,
                columns
            );
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private string Q(string name) => AdoNetStoreSupport.Quote(_dialect, name);

    private string P(string name) => AdoNetStoreSupport.ParameterPrefix(_dialect) + name;

    private void Add(DbCommand command, string name, object? value, DbType? dbType = null) =>
        AdoNetStoreSupport.AddParameter(command, _dialect, name, value, dbType);
}
