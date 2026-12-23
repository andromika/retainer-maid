using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Persistence;

public sealed class SqliteSnapshotRepository : ISnapshotRepository, IMarketPriceRepository, IOwnershipCacheRepository, IOverrideRepository, IExecutionJournalRepository, INpcSaleAuditRepository, IUsageStatsRepository, IRetainerRoleRepository, IStackLayoutOverrideRepository, IPluginSettingsRepository
{
    private const int CurrentSchemaVersion = 15;

    private readonly string _connectionString;
    private readonly Lock _gate = new();
    private SqliteConnection? _connection;
    private int _disposed;
    private int _disposeState;

    public SqliteSnapshotRepository(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        _connectionString = builder.ConnectionString;
    }

    public void Initialize()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            ExecuteNonQuery(conn, "PRAGMA journal_mode = WAL;");
            ExecuteNonQuery(conn, "PRAGMA foreign_keys = ON;");

            ExecuteNonQuery(conn, """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    applied_at_utc TEXT NOT NULL
                );
                """);

            var existingVersion = GetCurrentSchemaVersion(conn);
            if (existingVersion < 1)
            {
                ApplyMigrationV1(conn);
            }

            if (existingVersion < 2)
            {
                ApplyMigrationV2(conn);
            }

            if (existingVersion < 3)
            {
                ApplyMigrationV3(conn);
            }

            if (existingVersion < 4)
            {
                ApplyMigrationV4(conn);
            }

            if (existingVersion < 5)
            {
                ApplyMigrationV5(conn);
            }

            if (existingVersion < 6)
            {
                ApplyMigrationV6(conn);
            }

            if (existingVersion < 7)
            {
                ApplyMigrationV7(conn);
            }

            if (existingVersion < 8)
            {
                ApplyMigrationV8(conn);
            }

            if (existingVersion < 9)
            {
                ApplyMigrationV9(conn);
            }

            if (existingVersion < 10)
            {
                ApplyMigrationV10(conn);
            }

            if (existingVersion < 11)
            {
                ApplyMigrationV11(conn);
            }

            if (existingVersion < 12)
            {
                ApplyMigrationV12(conn);
            }

            if (existingVersion < 13)
            {
                ApplyMigrationV13(conn);
            }

            if (existingVersion < 14)
            {
                ApplyMigrationV14(conn);
            }

            if (existingVersion < 15)
            {
                ApplyMigrationV15(conn);
            }
        }
    }

    private static void ApplyMigrationV15(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        TryAddColumn(conn, tx, "market_prices", "avg_purchase_3d_nq", "REAL NULL");
        TryAddColumn(conn, tx, "market_prices", "avg_purchase_3d_hq", "REAL NULL");
        TryAddColumn(conn, tx, "market_prices", "avg_purchase_3d", "REAL NULL");
        TryAddColumn(conn, tx, "market_prices", "last_purchase_utc", "TEXT NULL");

        // Invalidate cached market prices fetched before 3-day actual purchase averages and
        // 7-day purchase timestamps were tracked so fresh history data is populated.
        ExecuteNonQuery(conn, "DELETE FROM market_prices;", tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 15);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void ApplyMigrationV14(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        TryAddColumn(conn, tx, "stack_layout_overrides", "marked_gc_turn_in", "INTEGER NOT NULL DEFAULT 0");
        TryAddColumn(conn, tx, "stack_layout_overrides", "marked_for_npc_sale", "INTEGER NOT NULL DEFAULT 0");
        TryAddColumn(conn, tx, "stack_layout_overrides", "marked_for_desynth", "INTEGER NOT NULL DEFAULT 0");

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 14);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void ApplyMigrationV13(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        TryAddColumn(conn, tx, "item_overrides", "marked_gc_turn_in", "INTEGER NOT NULL DEFAULT 0");
        TryAddColumn(conn, tx, "item_overrides", "marked_for_npc_sale", "INTEGER NOT NULL DEFAULT 0");
        TryAddColumn(conn, tx, "item_overrides", "marked_for_desynth", "INTEGER NOT NULL DEFAULT 0");

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 13);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void ApplyMigrationV12(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        TryAddColumn(conn, tx, "containers", "retainer_order", "INTEGER NULL");

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 12);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void ApplyMigrationV11(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        // Invalidate cached market prices fetched from the legacy /api/v2/{world}/{ids} endpoint
        // (which truncated velocity to 5 history entries) so /api/v2/aggregated populates accurate data.
        ExecuteNonQuery(conn, "DELETE FROM market_prices;", tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 11);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void ApplyMigrationV10(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        // Invalidate previously cached market prices fetched with `entries=0`, which
        // caused Universalis to return 0.0 for all sale velocity fields.
        ExecuteNonQuery(conn, "DELETE FROM market_prices;", tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 10);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void ApplyMigrationV9(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        TryAddColumn(conn, tx, "retainer_role_configs", "preferred_groups_json", "TEXT NOT NULL DEFAULT '[]'");
        TryAddColumn(conn, tx, "retainer_role_configs", "secondary_groups_json", "TEXT NOT NULL DEFAULT '[]'");

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 9);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void TryAddColumn(SqliteConnection conn, SqliteTransaction tx, string table, string column, string definition)
    {
        var exists = false;
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = $"PRAGMA table_info({table});";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (!exists)
        {
            ExecuteNonQuery(conn, $"ALTER TABLE {table} ADD COLUMN {column} {definition};", tx);
        }
    }

    public void SaveContainerSnapshot(
        ulong characterContentId,
        string characterName,
        string homeWorld,
        ContainerSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            var nowUtc = DateTimeOffset.UtcNow;
            UpsertCharacter(conn, tx, characterContentId, characterName, homeWorld, nowUtc);

            var capturedAtText = snapshot.CapturedAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

            using (var upsertContainer = conn.CreateCommand())
            {
                upsertContainer.Transaction = tx;
                upsertContainer.CommandText = """
                    INSERT INTO containers (
                        character_content_id, container_id, display_name, container_type, capacity,
                        is_available, access_mode, capabilities, retainer_id, retainer_order, is_paid_retainer, captured_at_utc
                    ) VALUES (
                        $charId, $containerId, $displayName, $containerType, $capacity,
                        $isAvailable, $accessMode, $capabilities, $retainerId, $retainerOrder, $isPaidRetainer, $capturedAt
                    )
                    ON CONFLICT(character_content_id, container_id) DO UPDATE SET
                        display_name = excluded.display_name,
                        container_type = excluded.container_type,
                        capacity = excluded.capacity,
                        is_available = excluded.is_available,
                        access_mode = excluded.access_mode,
                        capabilities = excluded.capabilities,
                        retainer_id = excluded.retainer_id,
                        retainer_order = COALESCE(excluded.retainer_order, containers.retainer_order),
                        is_paid_retainer = excluded.is_paid_retainer,
                        captured_at_utc = excluded.captured_at_utc;
                    """;

                upsertContainer.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                upsertContainer.Parameters.AddWithValue("$containerId", snapshot.ContainerId);
                upsertContainer.Parameters.AddWithValue("$displayName", snapshot.DisplayName);
                upsertContainer.Parameters.AddWithValue("$containerType", (int)snapshot.Type);
                upsertContainer.Parameters.AddWithValue("$capacity", snapshot.Capacity);
                upsertContainer.Parameters.AddWithValue("$isAvailable", snapshot.IsAvailable ? 1 : 0);
                upsertContainer.Parameters.AddWithValue("$accessMode", (int)snapshot.Access);
                upsertContainer.Parameters.AddWithValue("$capabilities", (int)snapshot.Capabilities);
                upsertContainer.Parameters.AddWithValue("$retainerId", snapshot.RetainerId.HasValue ? unchecked((long)snapshot.RetainerId.Value) : DBNull.Value);
                upsertContainer.Parameters.AddWithValue("$retainerOrder", snapshot.RetainerOrder.HasValue ? snapshot.RetainerOrder.Value : DBNull.Value);
                upsertContainer.Parameters.AddWithValue("$isPaidRetainer", snapshot.IsPaidRetainer.HasValue ? (snapshot.IsPaidRetainer.Value ? 1 : 0) : DBNull.Value);
                upsertContainer.Parameters.AddWithValue("$capturedAt", (object?)capturedAtText ?? DBNull.Value);
                upsertContainer.ExecuteNonQuery();
            }

            using (var deleteItems = conn.CreateCommand())
            {
                deleteItems.Transaction = tx;
                deleteItems.CommandText = """
                    DELETE FROM item_stacks
                    WHERE character_content_id = $charId AND container_id = $containerId;
                    """;
                deleteItems.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                deleteItems.Parameters.AddWithValue("$containerId", snapshot.ContainerId);
                deleteItems.ExecuteNonQuery();
            }

            if (snapshot.Items.Count > 0)
            {
                using var insertItem = conn.CreateCommand();
                insertItem.Transaction = tx;
                insertItem.CommandText = """
                    INSERT INTO item_stacks (
                        character_content_id, container_id, sub_container_key, slot_index,
                        item_id, quantity, is_hq, spiritbond, condition,
                        materia_ids_json, materia_grades_json, stain_ids_json,
                        glamour_id, crafter_content_id, flags, identity_key, captured_at_utc
                    ) VALUES (
                        $charId, $containerId, $subContainerKey, $slotIndex,
                        $itemId, $quantity, $isHq, $spiritbond, $condition,
                        $materiaIds, $materiaGrades, $stainIds,
                        $glamourId, $crafterId, $flags, $identityKey, $capturedAt
                    );
                    """;

                var pCharId = insertItem.Parameters.Add("$charId", SqliteType.Integer);
                var pContainerId = insertItem.Parameters.Add("$containerId", SqliteType.Text);
                var pSubKey = insertItem.Parameters.Add("$subContainerKey", SqliteType.Text);
                var pSlot = insertItem.Parameters.Add("$slotIndex", SqliteType.Integer);
                var pItemId = insertItem.Parameters.Add("$itemId", SqliteType.Integer);
                var pQuantity = insertItem.Parameters.Add("$quantity", SqliteType.Integer);
                var pIsHq = insertItem.Parameters.Add("$isHq", SqliteType.Integer);
                var pSpiritbond = insertItem.Parameters.Add("$spiritbond", SqliteType.Integer);
                var pCondition = insertItem.Parameters.Add("$condition", SqliteType.Integer);
                var pMateriaIds = insertItem.Parameters.Add("$materiaIds", SqliteType.Text);
                var pMateriaGrades = insertItem.Parameters.Add("$materiaGrades", SqliteType.Text);
                var pStainIds = insertItem.Parameters.Add("$stainIds", SqliteType.Text);
                var pGlamourId = insertItem.Parameters.Add("$glamourId", SqliteType.Integer);
                var pCrafterId = insertItem.Parameters.Add("$crafterId", SqliteType.Integer);
                var pFlags = insertItem.Parameters.Add("$flags", SqliteType.Integer);
                var pIdentityKey = insertItem.Parameters.Add("$identityKey", SqliteType.Text);
                var pCapturedAt = insertItem.Parameters.Add("$capturedAt", SqliteType.Text);

                foreach (var item in snapshot.Items)
                {
                    pCharId.Value = unchecked((long)characterContentId);
                    pContainerId.Value = snapshot.ContainerId;
                    pSubKey.Value = item.SubContainerKey;
                    pSlot.Value = item.SlotIndex;
                    pItemId.Value = (long)item.ItemId;
                    pQuantity.Value = item.Quantity;
                    pIsHq.Value = item.IsHq ? 1 : 0;
                    pSpiritbond.Value = (int)item.SpiritbondOrCollectability;
                    pCondition.Value = (int)item.Condition;
                    pMateriaIds.Value = JsonSerializer.Serialize(item.MateriaIds);
                    pMateriaGrades.Value = JsonSerializer.Serialize(item.MateriaGrades);
                    pStainIds.Value = JsonSerializer.Serialize(item.StainIds);
                    pGlamourId.Value = (long)item.GlamourId;
                    pCrafterId.Value = unchecked((long)item.CrafterContentId);
                    pFlags.Value = (int)item.Flags;
                    pIdentityKey.Value = item.IdentityKey;
                    pCapturedAt.Value = item.CapturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                    insertItem.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public void UpdateContainerAvailability(
        ulong characterContentId,
        string characterName,
        string homeWorld,
        ContainerDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            UpsertCharacter(conn, tx, characterContentId, characterName, homeWorld, DateTimeOffset.UtcNow);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO containers (
                    character_content_id, container_id, display_name, container_type, capacity,
                    is_available, access_mode, capabilities, retainer_id, retainer_order, is_paid_retainer, captured_at_utc
                ) VALUES (
                    $charId, $containerId, $displayName, $containerType, $capacity,
                    $isAvailable, $accessMode, $capabilities, $retainerId, $retainerOrder, $isPaidRetainer, NULL
                )
                ON CONFLICT(character_content_id, container_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    container_type = excluded.container_type,
                    capacity = excluded.capacity,
                    is_available = excluded.is_available,
                    access_mode = excluded.access_mode,
                    capabilities = excluded.capabilities,
                    retainer_id = excluded.retainer_id,
                    retainer_order = COALESCE(excluded.retainer_order, containers.retainer_order),
                    is_paid_retainer = excluded.is_paid_retainer;
                """;

            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
            cmd.Parameters.AddWithValue("$containerId", descriptor.ContainerId);
            cmd.Parameters.AddWithValue("$displayName", descriptor.DisplayName);
            cmd.Parameters.AddWithValue("$containerType", (int)descriptor.Type);
            cmd.Parameters.AddWithValue("$capacity", descriptor.Capacity);
            cmd.Parameters.AddWithValue("$isAvailable", descriptor.IsAvailable ? 1 : 0);
            cmd.Parameters.AddWithValue("$accessMode", (int)descriptor.Access);
            cmd.Parameters.AddWithValue("$capabilities", (int)descriptor.Capabilities);
            cmd.Parameters.AddWithValue("$retainerId", descriptor.RetainerId.HasValue ? unchecked((long)descriptor.RetainerId.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$retainerOrder", descriptor.RetainerOrder.HasValue ? descriptor.RetainerOrder.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$isPaidRetainer", descriptor.IsPaidRetainer.HasValue ? (descriptor.IsPaidRetainer.Value ? 1 : 0) : DBNull.Value);
            cmd.ExecuteNonQuery();

            tx.Commit();
        }
    }

    public IReadOnlyList<ContainerSnapshot> LoadCharacterSnapshots(ulong characterContentId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            var itemsByContainer = new Dictionary<string, List<ItemStack>>(StringComparer.Ordinal);
            using (var itemCmd = conn.CreateCommand())
            {
                itemCmd.CommandText = """
                    SELECT container_id, sub_container_key, slot_index, item_id, quantity, is_hq,
                           spiritbond, condition, materia_ids_json, materia_grades_json, stain_ids_json,
                           glamour_id, crafter_content_id, flags, identity_key, captured_at_utc
                    FROM item_stacks
                    WHERE character_content_id = $charId
                    ORDER BY container_id, sub_container_key, slot_index;
                    """;
                itemCmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

                using var reader = itemCmd.ExecuteReader();
                while (reader.Read())
                {
                    var containerId = reader.GetString(0);
                    if (!itemsByContainer.TryGetValue(containerId, out var list))
                    {
                        list = [];
                        itemsByContainer[containerId] = list;
                    }

                    list.Add(new ItemStack
                    {
                        ContainerId = containerId,
                        SubContainerKey = reader.GetString(1),
                        SlotIndex = reader.GetInt32(2),
                        ItemId = (uint)reader.GetInt64(3),
                        Quantity = reader.GetInt32(4),
                        IsHq = reader.GetInt32(5) != 0,
                        SpiritbondOrCollectability = (ushort)reader.GetInt32(6),
                        Condition = (ushort)reader.GetInt32(7),
                        MateriaIds = JsonSerializer.Deserialize<ushort[]>(reader.GetString(8)) ?? [],
                        MateriaGrades = JsonSerializer.Deserialize<byte[]>(reader.GetString(9)) ?? [],
                        StainIds = JsonSerializer.Deserialize<byte[]>(reader.GetString(10)) ?? [],
                        GlamourId = (uint)reader.GetInt64(11),
                        CrafterContentId = unchecked((ulong)reader.GetInt64(12)),
                        Flags = (ItemFlags)reader.GetInt32(13),
                        IdentityKey = reader.GetString(14),
                        CapturedAtUtc = DateTimeOffset.Parse(reader.GetString(15), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    });
                }
            }

            var snapshots = new List<ContainerSnapshot>();
            using (var containerCmd = conn.CreateCommand())
            {
                containerCmd.CommandText = """
                    SELECT container_id, display_name, container_type, capacity, is_available,
                           access_mode, capabilities, retainer_id, retainer_order, is_paid_retainer, captured_at_utc
                    FROM containers
                    WHERE character_content_id = $charId
                    ORDER BY container_type, COALESCE(retainer_order, 2147483647), COALESCE(retainer_id, 9223372036854775807), display_name;
                    """;
                containerCmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

                using var reader = containerCmd.ExecuteReader();
                while (reader.Read())
                {
                    var containerId = reader.GetString(0);
                    DateTimeOffset? capturedAt = reader.IsDBNull(10)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

                    snapshots.Add(new ContainerSnapshot
                    {
                        ContainerId = containerId,
                        DisplayName = reader.GetString(1),
                        Type = (ContainerType)reader.GetInt32(2),
                        Capacity = reader.GetInt32(3),
                        IsAvailable = reader.GetInt32(4) != 0,
                        Access = (ContainerAccess)reader.GetInt32(5),
                        Capabilities = (ContainerCapabilities)reader.GetInt32(6),
                        RetainerId = reader.IsDBNull(7) ? null : unchecked((ulong)reader.GetInt64(7)),
                        RetainerOrder = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                        IsPaidRetainer = reader.IsDBNull(9) ? null : reader.GetInt32(9) != 0,
                        CapturedAtUtc = capturedAt,
                        IsLiveCapture = false,
                        Items = itemsByContainer.TryGetValue(containerId, out var items) ? items : [],
                    });
                }
            }

            return ContainerOrdering.OrderContainers(snapshots);
        }
    }

    public void UpsertMarketPrices(IEnumerable<MarketPriceRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO market_prices (
                    scope_type, scope_name, item_id,
                    min_price_nq, min_price_hq, current_average_price,
                    avg_purchase_3d_nq, avg_purchase_3d_hq, avg_purchase_3d,
                    last_purchase_utc,
                    regular_velocity, nq_velocity, hq_velocity,
                    last_upload_utc, fetched_at_utc
                ) VALUES (
                    $scopeType, $scopeName, $itemId,
                    $minNq, $minHq, $avgPrice,
                    $avg3dNq, $avg3dHq, $avg3d,
                    $lastPurchase,
                    $regVel, $nqVel, $hqVel,
                    $lastUpload, $fetchedAt
                )
                ON CONFLICT(scope_type, scope_name, item_id) DO UPDATE SET
                    min_price_nq = excluded.min_price_nq,
                    min_price_hq = excluded.min_price_hq,
                    current_average_price = excluded.current_average_price,
                    avg_purchase_3d_nq = excluded.avg_purchase_3d_nq,
                    avg_purchase_3d_hq = excluded.avg_purchase_3d_hq,
                    avg_purchase_3d = excluded.avg_purchase_3d,
                    last_purchase_utc = excluded.last_purchase_utc,
                    regular_velocity = excluded.regular_velocity,
                    nq_velocity = excluded.nq_velocity,
                    hq_velocity = excluded.hq_velocity,
                    last_upload_utc = excluded.last_upload_utc,
                    fetched_at_utc = excluded.fetched_at_utc;
                """;

            var pScopeType = cmd.Parameters.Add("$scopeType", SqliteType.Integer);
            var pScopeName = cmd.Parameters.Add("$scopeName", SqliteType.Text);
            var pItemId = cmd.Parameters.Add("$itemId", SqliteType.Integer);
            var pMinNq = cmd.Parameters.Add("$minNq", SqliteType.Integer);
            var pMinHq = cmd.Parameters.Add("$minHq", SqliteType.Integer);
            var pAvgPrice = cmd.Parameters.Add("$avgPrice", SqliteType.Real);
            var pAvg3dNq = cmd.Parameters.Add("$avg3dNq", SqliteType.Real);
            var pAvg3dHq = cmd.Parameters.Add("$avg3dHq", SqliteType.Real);
            var pAvg3d = cmd.Parameters.Add("$avg3d", SqliteType.Real);
            var pLastPurchase = cmd.Parameters.Add("$lastPurchase", SqliteType.Text);
            var pRegVel = cmd.Parameters.Add("$regVel", SqliteType.Real);
            var pNqVel = cmd.Parameters.Add("$nqVel", SqliteType.Real);
            var pHqVel = cmd.Parameters.Add("$hqVel", SqliteType.Real);
            var pLastUpload = cmd.Parameters.Add("$lastUpload", SqliteType.Text);
            var pFetchedAt = cmd.Parameters.Add("$fetchedAt", SqliteType.Text);

            foreach (var r in records)
            {
                pScopeType.Value = (int)r.Scope;
                pScopeName.Value = r.ScopeName;
                pItemId.Value = (long)r.ItemId;
                pMinNq.Value = r.MinPriceNq.HasValue ? r.MinPriceNq.Value : DBNull.Value;
                pMinHq.Value = r.MinPriceHq.HasValue ? r.MinPriceHq.Value : DBNull.Value;
                pAvgPrice.Value = r.CurrentAveragePrice.HasValue ? r.CurrentAveragePrice.Value : DBNull.Value;
                pAvg3dNq.Value = r.AveragePurchasePrice3DaysNq.HasValue ? r.AveragePurchasePrice3DaysNq.Value : DBNull.Value;
                pAvg3dHq.Value = r.AveragePurchasePrice3DaysHq.HasValue ? r.AveragePurchasePrice3DaysHq.Value : DBNull.Value;
                pAvg3d.Value = r.AveragePurchasePrice3Days.HasValue ? r.AveragePurchasePrice3Days.Value : DBNull.Value;
                pLastPurchase.Value = r.LastPurchaseTimeUtc.HasValue
                    ? r.LastPurchaseTimeUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    : DBNull.Value;
                pRegVel.Value = r.RegularSaleVelocity.HasValue ? r.RegularSaleVelocity.Value : DBNull.Value;
                pNqVel.Value = r.NqSaleVelocity.HasValue ? r.NqSaleVelocity.Value : DBNull.Value;
                pHqVel.Value = r.HqSaleVelocity.HasValue ? r.HqSaleVelocity.Value : DBNull.Value;
                pLastUpload.Value = r.LastUploadTimeUtc.HasValue
                    ? r.LastUploadTimeUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    : DBNull.Value;
                pFetchedAt.Value = r.FetchedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public MarketPriceRecord? GetMarketPrice(MarketScope scope, string scopeName, uint itemId)
    {
        var dict = GetMarketPrices(scope, scopeName, [itemId]);
        return dict.TryGetValue(itemId, out var record) ? record : null;
    }

    public IReadOnlyDictionary<uint, MarketPriceRecord> GetMarketPrices(MarketScope scope, string scopeName, IEnumerable<uint> itemIds)
    {
        var result = new Dictionary<uint, MarketPriceRecord>();
        if (scope == MarketScope.None || string.IsNullOrWhiteSpace(scopeName))
        {
            return result;
        }

        var wanted = itemIds.Where(id => id != 0).ToHashSet();
        if (wanted.Count == 0)
        {
            return result;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT item_id, min_price_nq, min_price_hq, current_average_price,
                       avg_purchase_3d_nq, avg_purchase_3d_hq, avg_purchase_3d, last_purchase_utc,
                       regular_velocity, nq_velocity, hq_velocity, last_upload_utc, fetched_at_utc
                FROM market_prices
                WHERE scope_type = $scopeType AND scope_name = $scopeName;
                """;
            cmd.Parameters.AddWithValue("$scopeType", (int)scope);
            cmd.Parameters.AddWithValue("$scopeName", scopeName);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var itemId = (uint)reader.GetInt64(0);
                if (!wanted.Contains(itemId))
                {
                    continue;
                }

                result[itemId] = new MarketPriceRecord
                {
                    ItemId = itemId,
                    Scope = scope,
                    ScopeName = scopeName,
                    MinPriceNq = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    MinPriceHq = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    CurrentAveragePrice = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                    AveragePurchasePrice3DaysNq = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                    AveragePurchasePrice3DaysHq = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    AveragePurchasePrice3Days = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                    LastPurchaseTimeUtc = reader.IsDBNull(7)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    RegularSaleVelocity = reader.IsDBNull(8) ? null : reader.GetDouble(8),
                    NqSaleVelocity = reader.IsDBNull(9) ? null : reader.GetDouble(9),
                    HqSaleVelocity = reader.IsDBNull(10) ? null : reader.GetDouble(10),
                    LastUploadTimeUtc = reader.IsDBNull(11)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    FetchedAtUtc = DateTimeOffset.Parse(reader.GetString(12), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                };
            }

            return result;
        }
    }

    public void SaveOwnedItemSet(ulong characterContentId, string sourceKey, IEnumerable<uint> itemIds, DateTimeOffset capturedAtUtc)
    {
        if (characterContentId == 0 || string.IsNullOrWhiteSpace(sourceKey))
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            using (var ensureChar = conn.CreateCommand())
            {
                ensureChar.Transaction = tx;
                ensureChar.CommandText = """
                    INSERT INTO characters (content_id, name, home_world, last_seen_utc)
                    VALUES ($id, '', '', $seen)
                    ON CONFLICT(content_id) DO NOTHING;
                    """;
                ensureChar.Parameters.AddWithValue("$id", unchecked((long)characterContentId));
                ensureChar.Parameters.AddWithValue("$seen", capturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                ensureChar.ExecuteNonQuery();
            }

            using (var deleteCmd = conn.CreateCommand())
            {
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = """
                    DELETE FROM ownership_cache
                    WHERE character_content_id = $charId AND source_key = $sourceKey;
                    """;
                deleteCmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                deleteCmd.Parameters.AddWithValue("$sourceKey", sourceKey);
                deleteCmd.ExecuteNonQuery();
            }

            var capturedText = capturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            using (var insertCmd = conn.CreateCommand())
            {
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO ownership_cache (character_content_id, source_key, item_id, captured_at_utc)
                    VALUES ($charId, $sourceKey, $itemId, $capturedAt);
                    """;
                var pCharId = insertCmd.Parameters.Add("$charId", SqliteType.Integer);
                var pSource = insertCmd.Parameters.Add("$sourceKey", SqliteType.Text);
                var pItemId = insertCmd.Parameters.Add("$itemId", SqliteType.Integer);
                var pCaptured = insertCmd.Parameters.Add("$capturedAt", SqliteType.Text);

                foreach (var itemId in itemIds.Where(id => id != 0).Distinct())
                {
                    pCharId.Value = unchecked((long)characterContentId);
                    pSource.Value = sourceKey;
                    pItemId.Value = (long)itemId;
                    pCaptured.Value = capturedText;
                    insertCmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public (IReadOnlySet<uint> ItemIds, DateTimeOffset? CapturedAtUtc) LoadOwnedItemSet(ulong characterContentId, string sourceKey)
    {
        if (characterContentId == 0 || string.IsNullOrWhiteSpace(sourceKey))
        {
            return (new HashSet<uint>(), null);
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            var set = new HashSet<uint>();
            DateTimeOffset? capturedAt = null;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT item_id, captured_at_utc
                FROM ownership_cache
                WHERE character_content_id = $charId AND source_key = $sourceKey;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
            cmd.Parameters.AddWithValue("$sourceKey", sourceKey);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                set.Add((uint)reader.GetInt64(0));
                capturedAt ??= DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            }

            return (set, capturedAt);
        }
    }

    public void Dispose()
    {
        // Let only one thread run teardown. Other callers return at once.
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        SqliteConnection? connection;
        lock (_gate)
        {
            Volatile.Write(ref _disposed, 1);
            connection = _connection;
            _connection = null;
        }

        if (connection is null)
        {
            return;
        }

        // Closing SQLite can raise native exceptions. Never let them escape Dispose().
        try
        {
            connection.Close();
        }
        catch
        {
            // Ignore: the connection is no longer used.
        }

        try
        {
            connection.Dispose();
        }
        catch
        {
            // Ignore: the connection is no longer used.
        }
    }

    private SqliteConnection EnsureOpenConnection()
    {
        if (_connection is not null)
        {
            return _connection;
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
        }
        catch
        {
            try
            {
                connection.Dispose();
            }
            catch
            {
                // Ignore teardown errors for a connection that never opened.
            }

            throw;
        }

        _connection = connection;
        return connection;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private static int GetCurrentSchemaVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        var result = cmd.ExecuteScalar();
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static void ApplyMigrationV1(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS characters (
                content_id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                home_world TEXT NOT NULL,
                last_seen_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS containers (
                character_content_id INTEGER NOT NULL,
                container_id TEXT NOT NULL,
                display_name TEXT NOT NULL,
                container_type INTEGER NOT NULL,
                capacity INTEGER NOT NULL,
                is_available INTEGER NOT NULL,
                access_mode INTEGER NOT NULL,
                capabilities INTEGER NOT NULL,
                retainer_id INTEGER NULL,
                is_paid_retainer INTEGER NULL,
                captured_at_utc TEXT NULL,
                PRIMARY KEY (character_content_id, container_id),
                FOREIGN KEY (character_content_id) REFERENCES characters(content_id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS item_stacks (
                character_content_id INTEGER NOT NULL,
                container_id TEXT NOT NULL,
                sub_container_key TEXT NOT NULL,
                slot_index INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                quantity INTEGER NOT NULL,
                is_hq INTEGER NOT NULL,
                spiritbond INTEGER NOT NULL,
                condition INTEGER NOT NULL,
                materia_ids_json TEXT NOT NULL,
                materia_grades_json TEXT NOT NULL,
                stain_ids_json TEXT NOT NULL,
                glamour_id INTEGER NOT NULL,
                crafter_content_id INTEGER NOT NULL,
                flags INTEGER NOT NULL,
                identity_key TEXT NOT NULL,
                captured_at_utc TEXT NOT NULL,
                PRIMARY KEY (character_content_id, container_id, sub_container_key, slot_index),
                FOREIGN KEY (character_content_id, container_id) REFERENCES containers(character_content_id, container_id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_item_stacks_char_item
                ON item_stacks(character_content_id, item_id, is_hq);

            CREATE INDEX IF NOT EXISTS idx_item_stacks_char_identity
                ON item_stacks(character_content_id, identity_key);
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 1);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void ApplyMigrationV2(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS market_prices (
                scope_type INTEGER NOT NULL,
                scope_name TEXT NOT NULL,
                item_id INTEGER NOT NULL,
                min_price_nq INTEGER NULL,
                min_price_hq INTEGER NULL,
                current_average_price REAL NULL,
                regular_velocity REAL NULL,
                nq_velocity REAL NULL,
                hq_velocity REAL NULL,
                last_upload_utc TEXT NULL,
                fetched_at_utc TEXT NOT NULL,
                PRIMARY KEY (scope_type, scope_name, item_id)
            );

            CREATE TABLE IF NOT EXISTS ownership_cache (
                character_content_id INTEGER NOT NULL,
                source_key TEXT NOT NULL,
                item_id INTEGER NOT NULL,
                captured_at_utc TEXT NOT NULL,
                PRIMARY KEY (character_content_id, source_key, item_id),
                FOREIGN KEY (character_content_id) REFERENCES characters(content_id) ON DELETE CASCADE
            );
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 2);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    public void UpsertOverride(ulong characterContentId, UserItemOverride itemOverride)
    {
        ArgumentNullException.ThrowIfNull(itemOverride);
        if (characterContentId == 0 || itemOverride.ItemId == 0)
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            using (var ensureChar = conn.CreateCommand())
            {
                ensureChar.Transaction = tx;
                ensureChar.CommandText = """
                    INSERT INTO characters (content_id, name, home_world, last_seen_utc)
                    VALUES ($id, '', '', $seen)
                    ON CONFLICT(content_id) DO NOTHING;
                    """;
                ensureChar.Parameters.AddWithValue("$id", unchecked((long)characterContentId));
                ensureChar.Parameters.AddWithValue("$seen", itemOverride.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                ensureChar.ExecuteNonQuery();
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO item_overrides (
                        character_content_id, item_id, is_off_limits, forced_disposition,
                        pinned_container_id, custom_tag, note, updated_at_utc,
                        marked_gc_turn_in, marked_for_npc_sale, marked_for_desynth
                    ) VALUES (
                        $charId, $itemId, $offLimits, $forcedDisp,
                        $pinnedContainer, $customTag, $note, $updatedAt,
                        $markedGcTurnIn, $markedNpcSale, $markedDesynth
                    )
                    ON CONFLICT(character_content_id, item_id) DO UPDATE SET
                        is_off_limits = excluded.is_off_limits,
                        forced_disposition = excluded.forced_disposition,
                        pinned_container_id = excluded.pinned_container_id,
                        custom_tag = excluded.custom_tag,
                        note = excluded.note,
                        updated_at_utc = excluded.updated_at_utc,
                        marked_gc_turn_in = excluded.marked_gc_turn_in,
                        marked_for_npc_sale = excluded.marked_for_npc_sale,
                        marked_for_desynth = excluded.marked_for_desynth;
                    """;
                cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd.Parameters.AddWithValue("$itemId", (long)itemOverride.ItemId);
                cmd.Parameters.AddWithValue("$offLimits", itemOverride.IsOffLimits ? 1 : 0);
                cmd.Parameters.AddWithValue("$forcedDisp", itemOverride.ForcedDisposition.HasValue ? (int)itemOverride.ForcedDisposition.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$pinnedContainer", (object?)itemOverride.PinnedContainerId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$customTag", (object?)itemOverride.CustomTag ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$note", (object?)itemOverride.Note ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$updatedAt", itemOverride.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$markedGcTurnIn", itemOverride.MarkedForGcTurnIn ? 1 : 0);
                cmd.Parameters.AddWithValue("$markedNpcSale", itemOverride.MarkedForNpcSale ? 1 : 0);
                cmd.Parameters.AddWithValue("$markedDesynth", itemOverride.MarkedForDesynth ? 1 : 0);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void DeleteOverride(ulong characterContentId, uint itemId)
    {
        if (characterContentId == 0 || itemId == 0)
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM item_overrides
                WHERE character_content_id = $charId AND item_id = $itemId;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
            cmd.Parameters.AddWithValue("$itemId", (long)itemId);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyDictionary<uint, UserItemOverride> LoadOverrides(ulong characterContentId)
    {
        var result = new Dictionary<uint, UserItemOverride>();
        if (characterContentId == 0)
        {
            return result;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT item_id, is_off_limits, forced_disposition, pinned_container_id,
                       custom_tag, note, updated_at_utc,
                       marked_gc_turn_in, marked_for_npc_sale, marked_for_desynth
                FROM item_overrides
                WHERE character_content_id = $charId;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var itemId = (uint)reader.GetInt64(0);
                result[itemId] = new UserItemOverride
                {
                    ItemId = itemId,
                    IsOffLimits = reader.GetInt32(1) != 0,
                    ForcedDisposition = reader.IsDBNull(2) ? null : (ItemDisposition)reader.GetInt32(2),
                    PinnedContainerId = reader.IsDBNull(3) ? null : reader.GetString(3),
                    CustomTag = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Note = reader.IsDBNull(5) ? null : reader.GetString(5),
                    UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    MarkedForGcTurnIn = reader.GetInt32(7) != 0,
                    MarkedForNpcSale = reader.GetInt32(8) != 0,
                    MarkedForDesynth = reader.GetInt32(9) != 0,
                };
            }

            return result;
        }
    }

    private static void ApplyMigrationV3(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS item_overrides (
                character_content_id INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                is_off_limits INTEGER NOT NULL,
                forced_disposition INTEGER NULL,
                pinned_container_id TEXT NULL,
                custom_tag TEXT NULL,
                note TEXT NULL,
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (character_content_id, item_id),
                FOREIGN KEY (character_content_id) REFERENCES characters(content_id) ON DELETE CASCADE
            );
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 3);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    public void CreateExecutionRun(ExecutionRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            if (run.CharacterContentId != 0)
            {
                using var ensureChar = conn.CreateCommand();
                ensureChar.Transaction = tx;
                ensureChar.CommandText = """
                    INSERT INTO characters (content_id, name, home_world, last_seen_utc)
                    VALUES ($id, '', '', $seen)
                    ON CONFLICT(content_id) DO NOTHING;
                    """;
                ensureChar.Parameters.AddWithValue("$id", unchecked((long)run.CharacterContentId));
                ensureChar.Parameters.AddWithValue("$seen", run.StartedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                ensureChar.ExecuteNonQuery();
            }

            using (var insertRun = conn.CreateCommand())
            {
                insertRun.Transaction = tx;
                insertRun.CommandText = """
                    INSERT INTO execution_runs (
                        execution_id, character_content_id, plan_hash, mode, status, started_at_utc, updated_at_utc
                    ) VALUES (
                        $execId, $charId, $planHash, $mode, $status, $startedAt, $updatedAt
                    );
                    """;
                insertRun.Parameters.AddWithValue("$execId", run.ExecutionId);
                insertRun.Parameters.AddWithValue("$charId", unchecked((long)run.CharacterContentId));
                insertRun.Parameters.AddWithValue("$planHash", run.PlanHash);
                insertRun.Parameters.AddWithValue("$mode", (int)run.Mode);
                insertRun.Parameters.AddWithValue("$status", (int)run.Status);
                insertRun.Parameters.AddWithValue("$startedAt", run.StartedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                insertRun.Parameters.AddWithValue("$updatedAt", run.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                insertRun.ExecuteNonQuery();
            }

            foreach (var entry in run.Entries)
            {
                UpsertJournalEntryInternal(conn, tx, entry);
            }

            tx.Commit();
        }
    }

    public void UpdateRunStatus(string executionId, ExecutionRunStatus status, DateTimeOffset updatedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(executionId))
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE execution_runs
                SET status = $status, updated_at_utc = $updatedAt
                WHERE execution_id = $execId;
                """;
            cmd.Parameters.AddWithValue("$status", (int)status);
            cmd.Parameters.AddWithValue("$updatedAt", updatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$execId", executionId);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpsertJournalEntry(ExecutionJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();
            UpsertJournalEntryInternal(conn, tx, entry);
            tx.Commit();
        }
    }

    public ExecutionRunRecord? LoadExecutionRun(string executionId)
    {
        if (string.IsNullOrWhiteSpace(executionId))
        {
            return null;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            ExecutionRunRecord? run = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT execution_id, character_content_id, plan_hash, mode, status, started_at_utc, updated_at_utc
                    FROM execution_runs
                    WHERE execution_id = $execId;
                    """;
                cmd.Parameters.AddWithValue("$execId", executionId);

                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    run = new ExecutionRunRecord
                    {
                        ExecutionId = reader.GetString(0),
                        CharacterContentId = unchecked((ulong)reader.GetInt64(1)),
                        PlanHash = reader.GetString(2),
                        Mode = (ExecutionMode)reader.GetInt32(3),
                        Status = (ExecutionRunStatus)reader.GetInt32(4),
                        StartedAtUtc = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                        UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    };
                }
            }

            if (run is null)
            {
                return null;
            }

            LoadJournalEntriesIntoRun(conn, run);
            return run;
        }
    }

    public ExecutionRunRecord? LoadLatestActiveRun(ulong characterContentId)
    {
        if (characterContentId == 0)
        {
            return null;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            ExecutionRunRecord? run = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT execution_id, character_content_id, plan_hash, mode, status, started_at_utc, updated_at_utc
                    FROM execution_runs
                    WHERE character_content_id = $charId
                      AND mode = $guidedMode
                      AND status IN ($pending, $inProgress, $paused, $interrupted)
                    ORDER BY updated_at_utc DESC
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd.Parameters.AddWithValue("$guidedMode", (int)ExecutionMode.Guided);
                cmd.Parameters.AddWithValue("$pending", (int)ExecutionRunStatus.Pending);
                cmd.Parameters.AddWithValue("$inProgress", (int)ExecutionRunStatus.InProgress);
                cmd.Parameters.AddWithValue("$paused", (int)ExecutionRunStatus.Paused);
                cmd.Parameters.AddWithValue("$interrupted", (int)ExecutionRunStatus.Interrupted);

                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    run = new ExecutionRunRecord
                    {
                        ExecutionId = reader.GetString(0),
                        CharacterContentId = unchecked((ulong)reader.GetInt64(1)),
                        PlanHash = reader.GetString(2),
                        Mode = (ExecutionMode)reader.GetInt32(3),
                        Status = (ExecutionRunStatus)reader.GetInt32(4),
                        StartedAtUtc = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                        UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    };
                }
            }

            if (run is null)
            {
                return null;
            }

            LoadJournalEntriesIntoRun(conn, run);
            return run;
        }
    }

    public void ClearExecutionRuns(ulong characterContentId)
    {
        if (characterContentId == 0)
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            using (var deleteEntries = conn.CreateCommand())
            {
                deleteEntries.Transaction = tx;
                deleteEntries.CommandText = """
                    DELETE FROM execution_journal_entries
                    WHERE execution_id IN (
                        SELECT execution_id FROM execution_runs WHERE character_content_id = $charId
                    );
                    """;
                deleteEntries.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                deleteEntries.ExecuteNonQuery();
            }

            using (var deleteRuns = conn.CreateCommand())
            {
                deleteRuns.Transaction = tx;
                deleteRuns.CommandText = "DELETE FROM execution_runs WHERE character_content_id = $charId;";
                deleteRuns.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                deleteRuns.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private static void UpsertJournalEntryInternal(SqliteConnection conn, SqliteTransaction tx, ExecutionJournalEntry entry)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO execution_journal_entries (
                execution_id, operation_id, sequence_order, wave_index, kind, item_id, identity_key,
                quantity, source_container_id, source_sub_container_key, source_slot_index,
                destination_container_id, required_retainer_id, depends_on_json,
                before_state, after_state, status, error_message, timestamp_utc
            ) VALUES (
                $execId, $opId, $seqOrder, $wave, $kind, $itemId, $identityKey,
                $qty, $srcContainer, $srcSubKey, $srcSlot,
                $dstContainer, $reqRetainer, $dependsOn,
                $beforeState, $afterState, $status, $err, $ts
            )
            ON CONFLICT(execution_id, operation_id) DO UPDATE SET
                before_state = excluded.before_state,
                after_state = excluded.after_state,
                status = excluded.status,
                error_message = excluded.error_message,
                timestamp_utc = excluded.timestamp_utc;
            """;

        cmd.Parameters.AddWithValue("$execId", entry.ExecutionId);
        cmd.Parameters.AddWithValue("$opId", entry.OperationId);
        cmd.Parameters.AddWithValue("$seqOrder", entry.SequenceOrder);
        cmd.Parameters.AddWithValue("$wave", entry.WaveIndex);
        cmd.Parameters.AddWithValue("$kind", (int)entry.Kind);
        cmd.Parameters.AddWithValue("$itemId", (long)entry.ItemId);
        cmd.Parameters.AddWithValue("$identityKey", entry.IdentityKey);
        cmd.Parameters.AddWithValue("$qty", entry.Quantity);
        cmd.Parameters.AddWithValue("$srcContainer", entry.SourceContainerId);
        cmd.Parameters.AddWithValue("$srcSubKey", entry.SourceSubContainerKey);
        cmd.Parameters.AddWithValue("$srcSlot", entry.SourceSlotIndex);
        cmd.Parameters.AddWithValue("$dstContainer", entry.DestinationContainerId);
        cmd.Parameters.AddWithValue("$reqRetainer", entry.RequiredRetainerId.HasValue ? unchecked((long)entry.RequiredRetainerId.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("$dependsOn", JsonSerializer.Serialize(entry.DependsOnOperationIds));
        cmd.Parameters.AddWithValue("$beforeState", entry.BeforeState);
        cmd.Parameters.AddWithValue("$afterState", entry.AfterState);
        cmd.Parameters.AddWithValue("$status", (int)entry.Status);
        cmd.Parameters.AddWithValue("$err", (object?)entry.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", entry.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private static void LoadJournalEntriesIntoRun(SqliteConnection conn, ExecutionRunRecord run)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT execution_id, operation_id, sequence_order, wave_index, kind, item_id, identity_key,
                   quantity, source_container_id, source_sub_container_key, source_slot_index,
                   destination_container_id, required_retainer_id, depends_on_json,
                   before_state, after_state, status, error_message, timestamp_utc
            FROM execution_journal_entries
            WHERE execution_id = $execId
            ORDER BY sequence_order ASC;
            """;
        cmd.Parameters.AddWithValue("$execId", run.ExecutionId);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            run.Entries.Add(new ExecutionJournalEntry
            {
                ExecutionId = reader.GetString(0),
                OperationId = reader.GetString(1),
                SequenceOrder = reader.GetInt32(2),
                WaveIndex = reader.GetInt32(3),
                Kind = (MoveOperationKind)reader.GetInt32(4),
                ItemId = (uint)reader.GetInt64(5),
                IdentityKey = reader.GetString(6),
                Quantity = reader.GetInt32(7),
                SourceContainerId = reader.GetString(8),
                SourceSubContainerKey = reader.GetString(9),
                SourceSlotIndex = reader.GetInt32(10),
                DestinationContainerId = reader.GetString(11),
                RequiredRetainerId = reader.IsDBNull(12) ? null : unchecked((ulong)reader.GetInt64(12)),
                DependsOnOperationIds = JsonSerializer.Deserialize<string[]>(reader.GetString(13)) ?? [],
                BeforeState = reader.GetString(14),
                AfterState = reader.GetString(15),
                Status = (OperationJournalStatus)reader.GetInt32(16),
                ErrorMessage = reader.IsDBNull(17) ? null : reader.GetString(17),
                TimestampUtc = DateTimeOffset.Parse(reader.GetString(18), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            });
        }
    }

    private static void ApplyMigrationV4(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS execution_runs (
                execution_id TEXT PRIMARY KEY,
                character_content_id INTEGER NOT NULL,
                plan_hash TEXT NOT NULL,
                mode INTEGER NOT NULL,
                status INTEGER NOT NULL,
                started_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS execution_journal_entries (
                execution_id TEXT NOT NULL,
                operation_id TEXT NOT NULL,
                sequence_order INTEGER NOT NULL,
                wave_index INTEGER NOT NULL,
                kind INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                identity_key TEXT NOT NULL,
                quantity INTEGER NOT NULL,
                source_container_id TEXT NOT NULL,
                source_sub_container_key TEXT NOT NULL,
                source_slot_index INTEGER NOT NULL,
                destination_container_id TEXT NOT NULL,
                required_retainer_id INTEGER NULL,
                depends_on_json TEXT NOT NULL,
                before_state TEXT NOT NULL,
                after_state TEXT NOT NULL,
                status INTEGER NOT NULL,
                error_message TEXT NULL,
                timestamp_utc TEXT NOT NULL,
                PRIMARY KEY (execution_id, operation_id),
                FOREIGN KEY (execution_id) REFERENCES execution_runs(execution_id) ON DELETE CASCADE
            );
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 4);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    public void AppendSaleAudit(NpcSaleAuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO npc_sale_audit_log (
                    audit_id, sale_batch_id, character_content_id, vendor_name,
                    item_id, item_name, identity_key, quantity, is_hq,
                    source_container_id, source_sub_container_key, source_slot_index,
                    expected_unit_vendor_gil, expected_total_vendor_gil, actual_gil_delta,
                    status, error_message, timestamp_utc
                )
                VALUES (
                    $auditId, $batchId, $charId, $vendorName,
                    $itemId, $itemName, $identityKey, $qty, $isHq,
                    $srcContainer, $srcSubKey, $srcSlot,
                    $unitGil, $totalGil, $actualDelta,
                    $status, $err, $ts
                );
                """;
            cmd.Parameters.AddWithValue("$auditId", record.AuditId);
            cmd.Parameters.AddWithValue("$batchId", record.SaleBatchId);
            cmd.Parameters.AddWithValue("$charId", unchecked((long)record.CharacterContentId));
            cmd.Parameters.AddWithValue("$vendorName", record.VendorName);
            cmd.Parameters.AddWithValue("$itemId", (long)record.ItemId);
            cmd.Parameters.AddWithValue("$itemName", record.ItemName);
            cmd.Parameters.AddWithValue("$identityKey", record.IdentityKey);
            cmd.Parameters.AddWithValue("$qty", record.Quantity);
            cmd.Parameters.AddWithValue("$isHq", record.IsHq ? 1 : 0);
            cmd.Parameters.AddWithValue("$srcContainer", record.SourceContainerId);
            cmd.Parameters.AddWithValue("$srcSubKey", record.SourceSubContainerKey);
            cmd.Parameters.AddWithValue("$srcSlot", record.SourceSlotIndex);
            cmd.Parameters.AddWithValue("$unitGil", record.ExpectedUnitVendorGil);
            cmd.Parameters.AddWithValue("$totalGil", record.ExpectedTotalVendorGil);
            cmd.Parameters.AddWithValue("$actualDelta", record.ActualGilDelta.HasValue ? record.ActualGilDelta.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$status", (int)record.Status);
            cmd.Parameters.AddWithValue("$err", (object?)record.ErrorMessage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", record.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<NpcSaleAuditRecord> GetSaleAuditHistory(ulong characterContentId, int limit = 200)
    {
        if (limit <= 0)
        {
            return [];
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT audit_id, sale_batch_id, character_content_id, vendor_name,
                       item_id, item_name, identity_key, quantity, is_hq,
                       source_container_id, source_sub_container_key, source_slot_index,
                       expected_unit_vendor_gil, expected_total_vendor_gil, actual_gil_delta,
                       status, error_message, timestamp_utc
                FROM npc_sale_audit_log
                WHERE character_content_id = $charId
                ORDER BY timestamp_utc DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
            cmd.Parameters.AddWithValue("$limit", limit);

            var list = new List<NpcSaleAuditRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new NpcSaleAuditRecord
                {
                    AuditId = reader.GetString(0),
                    SaleBatchId = reader.GetString(1),
                    CharacterContentId = unchecked((ulong)reader.GetInt64(2)),
                    VendorName = reader.GetString(3),
                    ItemId = (uint)reader.GetInt64(4),
                    ItemName = reader.GetString(5),
                    IdentityKey = reader.GetString(6),
                    Quantity = reader.GetInt32(7),
                    IsHq = reader.GetInt32(8) != 0,
                    SourceContainerId = reader.GetString(9),
                    SourceSubContainerKey = reader.GetString(10),
                    SourceSlotIndex = reader.GetInt32(11),
                    ExpectedUnitVendorGil = reader.GetInt64(12),
                    ExpectedTotalVendorGil = reader.GetInt64(13),
                    ActualGilDelta = reader.IsDBNull(14) ? null : reader.GetInt64(14),
                    Status = (NpcSaleAuditStatus)reader.GetInt32(15),
                    ErrorMessage = reader.IsDBNull(16) ? null : reader.GetString(16),
                    TimestampUtc = DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                });
            }

            return list;
        }
    }

    private static void ApplyMigrationV5(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS npc_sale_audit_log (
                audit_id TEXT PRIMARY KEY,
                sale_batch_id TEXT NOT NULL,
                character_content_id INTEGER NOT NULL,
                vendor_name TEXT NOT NULL,
                item_id INTEGER NOT NULL,
                item_name TEXT NOT NULL,
                identity_key TEXT NOT NULL,
                quantity INTEGER NOT NULL,
                is_hq INTEGER NOT NULL,
                source_container_id TEXT NOT NULL,
                source_sub_container_key TEXT NOT NULL,
                source_slot_index INTEGER NOT NULL,
                expected_unit_vendor_gil INTEGER NOT NULL,
                expected_total_vendor_gil INTEGER NOT NULL,
                actual_gil_delta INTEGER NULL,
                status INTEGER NOT NULL,
                error_message TEXT NULL,
                timestamp_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_npc_sale_audit_char_ts
                ON npc_sale_audit_log(character_content_id, timestamp_utc DESC);
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 5);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    public void UpsertUsageStats(ulong characterContentId, IEnumerable<ItemUsageRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var tx = conn.BeginTransaction();
            foreach (var r in records)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO item_usage_stats (
                        character_content_id, item_id, seen_count, quantity_change_events,
                        retrieval_events, first_seen_utc, last_seen_utc, last_activity_utc
                    )
                    VALUES ($charId, $itemId, $seen, $qtyChanges, $retrievals, $first, $last, $activity)
                    ON CONFLICT(character_content_id, item_id) DO UPDATE SET
                        seen_count = excluded.seen_count,
                        quantity_change_events = excluded.quantity_change_events,
                        retrieval_events = excluded.retrieval_events,
                        last_seen_utc = excluded.last_seen_utc,
                        last_activity_utc = excluded.last_activity_utc;
                    """;
                cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd.Parameters.AddWithValue("$itemId", (long)r.ItemId);
                cmd.Parameters.AddWithValue("$seen", r.SeenCount);
                cmd.Parameters.AddWithValue("$qtyChanges", r.QuantityChangeEvents);
                cmd.Parameters.AddWithValue("$retrievals", r.RetrievalEvents);
                cmd.Parameters.AddWithValue("$first", r.FirstSeenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$last", r.LastSeenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$activity", r.LastActivityUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public IReadOnlyDictionary<uint, ItemUsageRecord> LoadUsageStats(ulong characterContentId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT character_content_id, item_id, seen_count, quantity_change_events,
                       retrieval_events, first_seen_utc, last_seen_utc, last_activity_utc
                FROM item_usage_stats
                WHERE character_content_id = $charId;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

            var result = new Dictionary<uint, ItemUsageRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var itemId = (uint)reader.GetInt64(1);
                result[itemId] = new ItemUsageRecord
                {
                    CharacterContentId = unchecked((ulong)reader.GetInt64(0)),
                    ItemId = itemId,
                    SeenCount = reader.GetInt32(2),
                    QuantityChangeEvents = reader.GetInt32(3),
                    RetrievalEvents = reader.GetInt32(4),
                    FirstSeenUtc = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    LastSeenUtc = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    LastActivityUtc = DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                };
            }

            return result;
        }
    }

    private static void ApplyMigrationV6(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS item_usage_stats (
                character_content_id INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                seen_count INTEGER NOT NULL,
                quantity_change_events INTEGER NOT NULL,
                retrieval_events INTEGER NOT NULL,
                first_seen_utc TEXT NOT NULL,
                last_seen_utc TEXT NOT NULL,
                last_activity_utc TEXT NOT NULL,
                PRIMARY KEY (character_content_id, item_id)
            );
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 6);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    public void AppendUsageEvents(IEnumerable<ItemUsageEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var tx = conn.BeginTransaction();
            foreach (var ev in events)
            {
                if (ev.CharacterContentId == 0 || ev.ItemId == 0 || ev.Quantity <= 0)
                {
                    continue;
                }

                var tsUtc = ev.TimestampUtc.ToUniversalTime();
                var dayStr = DateOnly.FromDateTime(tsUtc.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO item_usage_events (
                            character_content_id, item_id, is_hq, event_type, qty, container_id, timestamp_utc
                        )
                        VALUES ($charId, $itemId, $isHq, $type, $qty, $containerId, $ts);
                        """;
                    cmd.Parameters.AddWithValue("$charId", unchecked((long)ev.CharacterContentId));
                    cmd.Parameters.AddWithValue("$itemId", (long)ev.ItemId);
                    cmd.Parameters.AddWithValue("$isHq", ev.IsHq ? 1 : 0);
                    cmd.Parameters.AddWithValue("$type", (int)ev.EventType);
                    cmd.Parameters.AddWithValue("$qty", ev.Quantity);
                    cmd.Parameters.AddWithValue("$containerId", ev.ContainerId);
                    cmd.Parameters.AddWithValue("$ts", tsUtc.ToString("O", CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }

                using (var rollup = conn.CreateCommand())
                {
                    rollup.Transaction = tx;
                    rollup.CommandText = """
                        INSERT INTO item_usage_daily_rollup (
                            character_content_id, item_id, day_utc,
                            consumed_qty, crafted_qty, sold_qty, withdrawn_qty, deposited_qty, event_count
                        )
                        VALUES ($charId, $itemId, $day, $consumed, $crafted, $sold, $withdrawn, $deposited, 1)
                        ON CONFLICT(character_content_id, item_id, day_utc) DO UPDATE SET
                            consumed_qty = consumed_qty + excluded.consumed_qty,
                            crafted_qty = crafted_qty + excluded.crafted_qty,
                            sold_qty = sold_qty + excluded.sold_qty,
                            withdrawn_qty = withdrawn_qty + excluded.withdrawn_qty,
                            deposited_qty = deposited_qty + excluded.deposited_qty,
                            event_count = event_count + 1;
                        """;
                    rollup.Parameters.AddWithValue("$charId", unchecked((long)ev.CharacterContentId));
                    rollup.Parameters.AddWithValue("$itemId", (long)ev.ItemId);
                    rollup.Parameters.AddWithValue("$day", dayStr);
                    rollup.Parameters.AddWithValue("$consumed", ev.EventType == UsageEventType.Consumed ? ev.Quantity : 0);
                    rollup.Parameters.AddWithValue("$crafted", ev.EventType == UsageEventType.CraftedWith ? ev.Quantity : 0);
                    rollup.Parameters.AddWithValue("$sold", ev.EventType == UsageEventType.Sold ? ev.Quantity : 0);
                    rollup.Parameters.AddWithValue("$withdrawn", ev.EventType == UsageEventType.Withdrawn ? ev.Quantity : 0);
                    rollup.Parameters.AddWithValue("$deposited", ev.EventType == UsageEventType.Deposited ? ev.Quantity : 0);
                    rollup.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public IReadOnlyList<ItemUsageDailyRollup> LoadUsageRollups(ulong characterContentId, DateOnly sinceDayUtc)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT character_content_id, item_id, day_utc,
                       consumed_qty, crafted_qty, sold_qty, withdrawn_qty, deposited_qty, event_count
                FROM item_usage_daily_rollup
                WHERE character_content_id = $charId AND day_utc >= $sinceDay
                ORDER BY day_utc ASC;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
            cmd.Parameters.AddWithValue("$sinceDay", sinceDayUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

            var list = new List<ItemUsageDailyRollup>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ItemUsageDailyRollup
                {
                    CharacterContentId = unchecked((ulong)reader.GetInt64(0)),
                    ItemId = (uint)reader.GetInt64(1),
                    DayUtc = DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ConsumedQty = reader.GetInt32(3),
                    CraftedQty = reader.GetInt32(4),
                    SoldQty = reader.GetInt32(5),
                    WithdrawnQty = reader.GetInt32(6),
                    DepositedQty = reader.GetInt32(7),
                    EventCount = reader.GetInt32(8),
                });
            }

            return list;
        }
    }

    public IReadOnlyDictionary<uint, DateTimeOffset> LoadLastUsedUtcByItem(ulong characterContentId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT item_id, MAX(timestamp_utc)
                FROM item_usage_events
                WHERE character_content_id = $charId
                GROUP BY item_id;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

            var result = new Dictionary<uint, DateTimeOffset>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1))
                {
                    result[(uint)reader.GetInt64(0)] = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                }
            }

            return result;
        }
    }

    public int PruneUsageData(ulong characterContentId, DateTimeOffset olderThanUtc)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            var cutoffIso = olderThanUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var cutoffDay = DateOnly.FromDateTime(olderThanUtc.ToUniversalTime().UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            using var tx = conn.BeginTransaction();
            int deleted;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM item_usage_events WHERE character_content_id = $charId AND timestamp_utc < $cutoff;";
                cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd.Parameters.AddWithValue("$cutoff", cutoffIso);
                deleted = cmd.ExecuteNonQuery();
            }

            using (var cmd2 = conn.CreateCommand())
            {
                cmd2.Transaction = tx;
                cmd2.CommandText = "DELETE FROM item_usage_daily_rollup WHERE character_content_id = $charId AND day_utc < $cutoffDay;";
                cmd2.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd2.Parameters.AddWithValue("$cutoffDay", cutoffDay);
                deleted += cmd2.ExecuteNonQuery();
            }

            tx.Commit();
            return deleted;
        }
    }

    public void ClearUsageData(ulong characterContentId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var tx = conn.BeginTransaction();
            foreach (var table in new[] { "item_usage_events", "item_usage_daily_rollup", "item_usage_stats" })
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM {table} WHERE character_content_id = $charId;";
                cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void SaveRetainerRoles(ulong characterContentId, IReadOnlyDictionary<string, RetainerRoleConfig> roles, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(roles);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM retainer_role_configs WHERE character_content_id = $charId;";
                del.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                del.ExecuteNonQuery();
            }

            foreach (var role in roles.Values)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO retainer_role_configs (
                        character_content_id, container_id, role_name, tier, priority,
                        excluded, max_utilization, max_category_share, min_secondary_share,
                        preferred_dispositions_json, preferred_categories_json, secondary_categories_json,
                        preferred_groups_json, secondary_groups_json, updated_at_utc
                    )
                    VALUES (
                        $charId, $containerId, $roleName, $tier, $priority,
                        $excluded, $maxUtil, $maxCatShare, $minSecShare,
                        $dispJson, $prefCatJson, $secCatJson, $prefGroupJson, $secGroupJson, $updated
                    );
                    """;
                cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd.Parameters.AddWithValue("$containerId", role.ContainerId);
                cmd.Parameters.AddWithValue("$roleName", role.RoleName);
                cmd.Parameters.AddWithValue("$tier", (int)role.Tier);
                cmd.Parameters.AddWithValue("$priority", role.Priority);
                cmd.Parameters.AddWithValue("$excluded", role.ExcludedFromPlanning ? 1 : 0);
                cmd.Parameters.AddWithValue("$maxUtil", role.MaxUtilization);
                cmd.Parameters.AddWithValue("$maxCatShare", role.MaxCategoryShare);
                cmd.Parameters.AddWithValue("$minSecShare", role.MinSecondaryShare);
                cmd.Parameters.AddWithValue("$dispJson", JsonSerializer.Serialize(role.PreferredDispositions.Select(d => (int)d).ToArray()));
                cmd.Parameters.AddWithValue("$prefCatJson", JsonSerializer.Serialize(role.PreferredUiCategories.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()));
                cmd.Parameters.AddWithValue("$secCatJson", JsonSerializer.Serialize(role.SecondaryCategories.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()));
                cmd.Parameters.AddWithValue("$prefGroupJson", JsonSerializer.Serialize(role.PreferredStorageGroups.Select(g => (int)g).OrderBy(g => g).ToArray()));
                cmd.Parameters.AddWithValue("$secGroupJson", JsonSerializer.Serialize(role.SecondaryStorageGroups.Select(g => (int)g).OrderBy(g => g).ToArray()));
                cmd.Parameters.AddWithValue("$updated", nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public Dictionary<string, RetainerRoleConfig> LoadRetainerRoles(ulong characterContentId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT container_id, role_name, tier, priority, excluded,
                       max_utilization, max_category_share, min_secondary_share,
                       preferred_dispositions_json, preferred_categories_json, secondary_categories_json,
                       preferred_groups_json, secondary_groups_json
                FROM retainer_role_configs
                WHERE character_content_id = $charId;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

            var result = new Dictionary<string, RetainerRoleConfig>(StringComparer.Ordinal);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var containerId = reader.GetString(0);
                var dispInts = JsonSerializer.Deserialize<int[]>(reader.GetString(8)) ?? [];
                var prefCats = JsonSerializer.Deserialize<string[]>(reader.GetString(9)) ?? [];
                var secCats = JsonSerializer.Deserialize<string[]>(reader.GetString(10)) ?? [];
                var prefGroups = JsonSerializer.Deserialize<int[]>(reader.GetString(11)) ?? [];
                var secGroups = JsonSerializer.Deserialize<int[]>(reader.GetString(12)) ?? [];

                result[containerId] = new RetainerRoleConfig
                {
                    ContainerId = containerId,
                    RoleName = reader.GetString(1),
                    Tier = (StorageTier)reader.GetInt32(2),
                    Priority = reader.GetInt32(3),
                    ExcludedFromPlanning = reader.GetInt32(4) != 0,
                    MaxUtilization = reader.GetDouble(5),
                    MaxCategoryShare = reader.GetDouble(6),
                    MinSecondaryShare = reader.GetDouble(7),
                    PreferredDispositions = dispInts.Select(i => (ItemDisposition)i).ToHashSet(),
                    PreferredUiCategories = new HashSet<string>(prefCats, StringComparer.OrdinalIgnoreCase),
                    SecondaryCategories = new HashSet<string>(secCats, StringComparer.OrdinalIgnoreCase),
                    PreferredStorageGroups = prefGroups.Select(g => (StorageGroup)g).ToHashSet(),
                    SecondaryStorageGroups = secGroups.Select(g => (StorageGroup)g).ToHashSet(),
                };
            }

            return result;
        }
    }

    private static void ApplyMigrationV7(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS item_usage_events (
                event_id INTEGER PRIMARY KEY AUTOINCREMENT,
                character_content_id INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                is_hq INTEGER NOT NULL,
                event_type INTEGER NOT NULL,
                qty INTEGER NOT NULL,
                container_id TEXT NOT NULL,
                timestamp_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_item_usage_events_char_item_ts
                ON item_usage_events(character_content_id, item_id, timestamp_utc DESC);

            CREATE TABLE IF NOT EXISTS item_usage_daily_rollup (
                character_content_id INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                day_utc TEXT NOT NULL,
                consumed_qty INTEGER NOT NULL,
                crafted_qty INTEGER NOT NULL,
                sold_qty INTEGER NOT NULL,
                withdrawn_qty INTEGER NOT NULL,
                deposited_qty INTEGER NOT NULL,
                event_count INTEGER NOT NULL,
                PRIMARY KEY (character_content_id, item_id, day_utc)
            );

            CREATE TABLE IF NOT EXISTS retainer_role_configs (
                character_content_id INTEGER NOT NULL,
                container_id TEXT NOT NULL,
                role_name TEXT NOT NULL,
                tier INTEGER NOT NULL,
                priority INTEGER NOT NULL,
                excluded INTEGER NOT NULL,
                max_utilization REAL NOT NULL,
                max_category_share REAL NOT NULL,
                min_secondary_share REAL NOT NULL,
                preferred_dispositions_json TEXT NOT NULL,
                preferred_categories_json TEXT NOT NULL,
                secondary_categories_json TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (character_content_id, container_id)
            );
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 7);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    public void ReplaceStackLayoutOverrides(ulong characterContentId, IEnumerable<StackLayoutOverride> overrides, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (characterContentId == 0)
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();
            using var tx = conn.BeginTransaction();

            using (var ensureChar = conn.CreateCommand())
            {
                ensureChar.Transaction = tx;
                ensureChar.CommandText = """
                    INSERT INTO characters (content_id, name, home_world, last_seen_utc)
                    VALUES ($id, '', '', $seen)
                    ON CONFLICT(content_id) DO NOTHING;
                    """;
                ensureChar.Parameters.AddWithValue("$id", unchecked((long)characterContentId));
                ensureChar.Parameters.AddWithValue("$seen", nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                ensureChar.ExecuteNonQuery();
            }

            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM stack_layout_overrides WHERE character_content_id = $charId;";
                del.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                del.ExecuteNonQuery();
            }

            foreach (var ov in overrides)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO stack_layout_overrides (
                        character_content_id, origin_slot_key, identity_key, item_id, is_hq,
                        last_known_qty, target_container_id, preferred_target_slot,
                        is_protected_override, is_ambiguous, ambiguity_reason, updated_at_utc,
                        marked_gc_turn_in, marked_for_npc_sale, marked_for_desynth
                    ) VALUES (
                        $charId, $originKey, $identityKey, $itemId, $isHq,
                        $qty, $targetContainer, $prefSlot,
                        $protOverride, $isAmbiguous, $ambReason, $updatedAt,
                        $markedGcTurnIn, $markedNpcSale, $markedDesynth
                    );
                    """;
                cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));
                cmd.Parameters.AddWithValue("$originKey", ov.OriginSlotKey);
                cmd.Parameters.AddWithValue("$identityKey", ov.IdentityKey);
                cmd.Parameters.AddWithValue("$itemId", (long)ov.ItemId);
                cmd.Parameters.AddWithValue("$isHq", ov.IsHq ? 1 : 0);
                cmd.Parameters.AddWithValue("$qty", ov.LastKnownQuantity);
                cmd.Parameters.AddWithValue("$targetContainer", (object?)ov.TargetContainerId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$prefSlot", ov.PreferredTargetLinearSlot.HasValue ? ov.PreferredTargetLinearSlot.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$protOverride", ov.IsProtectedOverride.HasValue ? (ov.IsProtectedOverride.Value ? 1 : 0) : DBNull.Value);
                cmd.Parameters.AddWithValue("$isAmbiguous", ov.IsAmbiguous ? 1 : 0);
                cmd.Parameters.AddWithValue("$ambReason", (object?)ov.AmbiguityReason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$updatedAt", ov.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$markedGcTurnIn", ov.MarkedForGcTurnIn ? 1 : 0);
                cmd.Parameters.AddWithValue("$markedNpcSale", ov.MarkedForNpcSale ? 1 : 0);
                cmd.Parameters.AddWithValue("$markedDesynth", ov.MarkedForDesynth ? 1 : 0);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public IReadOnlyDictionary<string, StackLayoutOverride> LoadStackLayoutOverrides(ulong characterContentId)
    {
        var result = new Dictionary<string, StackLayoutOverride>(StringComparer.Ordinal);
        if (characterContentId == 0)
        {
            return result;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT origin_slot_key, identity_key, item_id, is_hq, last_known_qty,
                       target_container_id, preferred_target_slot, is_protected_override,
                       is_ambiguous, ambiguity_reason, updated_at_utc,
                       marked_gc_turn_in, marked_for_npc_sale, marked_for_desynth
                FROM stack_layout_overrides
                WHERE character_content_id = $charId;
                """;
            cmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var originKey = reader.GetString(0);
                result[originKey] = new StackLayoutOverride
                {
                    OriginSlotKey = originKey,
                    IdentityKey = reader.GetString(1),
                    ItemId = (uint)reader.GetInt64(2),
                    IsHq = reader.GetInt32(3) != 0,
                    LastKnownQuantity = reader.GetInt32(4),
                    TargetContainerId = reader.IsDBNull(5) ? null : reader.GetString(5),
                    PreferredTargetLinearSlot = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    IsProtectedOverride = reader.IsDBNull(7) ? null : reader.GetInt32(7) != 0,
                    IsAmbiguous = reader.GetInt32(8) != 0,
                    AmbiguityReason = reader.IsDBNull(9) ? null : reader.GetString(9),
                    UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    MarkedForGcTurnIn = reader.GetInt32(11) != 0,
                    MarkedForNpcSale = reader.GetInt32(12) != 0,
                    MarkedForDesynth = reader.GetInt32(13) != 0,
                };
            }
        }

        return result;
    }

    public void SaveLayoutOrder(ulong characterContentId, IReadOnlyDictionary<string, List<string>> order, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (characterContentId == 0)
        {
            return;
        }

        var key = $"layout.order.{characterContentId}";
        var json = JsonSerializer.Serialize(order);
        SaveSettingJson(key, json, nowUtc);
    }

    public IReadOnlyDictionary<string, List<string>> LoadLayoutOrder(ulong characterContentId)
    {
        if (characterContentId == 0)
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        var key = $"layout.order.{characterContentId}";
        var json = LoadSettingJson(key);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json);
            var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (loaded is not null)
            {
                foreach (var (containerId, keys) in loaded)
                {
                    result[containerId] = keys ?? [];
                }
            }

            return result;
        }
        catch (JsonException)
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }
    }

    public void SaveSettingJson(string key, string json, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Setting key cannot be empty.", nameof(key));
        }

        ArgumentNullException.ThrowIfNull(json);

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO plugin_kv_settings (setting_key, setting_value_json, updated_at_utc)
                VALUES ($key, $val, $updated)
                ON CONFLICT(setting_key) DO UPDATE SET
                    setting_value_json = excluded.setting_value_json,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$val", json);
            cmd.Parameters.AddWithValue("$updated", nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
    }

    public string? LoadSettingJson(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var conn = EnsureOpenConnection();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT setting_value_json FROM plugin_kv_settings WHERE setting_key = $key;";
            cmd.Parameters.AddWithValue("$key", key);
            var scalar = cmd.ExecuteScalar();
            return scalar as string;
        }
    }

    private static void ApplyMigrationV8(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS stack_layout_overrides (
                character_content_id INTEGER NOT NULL,
                origin_slot_key TEXT NOT NULL,
                identity_key TEXT NOT NULL,
                item_id INTEGER NOT NULL,
                is_hq INTEGER NOT NULL,
                last_known_qty INTEGER NOT NULL,
                target_container_id TEXT NULL,
                preferred_target_slot INTEGER NULL,
                is_protected_override INTEGER NULL,
                is_ambiguous INTEGER NOT NULL,
                ambiguity_reason TEXT NULL,
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (character_content_id, origin_slot_key),
                FOREIGN KEY (character_content_id) REFERENCES characters(content_id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS plugin_kv_settings (
                setting_key TEXT PRIMARY KEY,
                setting_value_json TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            """, tx);

        using var markCmd = conn.CreateCommand();
        markCmd.Transaction = tx;
        markCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES ($v, $now);";
        markCmd.Parameters.AddWithValue("$v", 8);
        markCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        markCmd.ExecuteNonQuery();

        tx.Commit();
    }

    private static void UpsertCharacter(
        SqliteConnection conn,
        SqliteTransaction tx,
        ulong contentId,
        string name,
        string homeWorld,
        DateTimeOffset nowUtc)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO characters (content_id, name, home_world, last_seen_utc)
            VALUES ($id, $name, $world, $seen)
            ON CONFLICT(content_id) DO UPDATE SET
                name = excluded.name,
                home_world = excluded.home_world,
                last_seen_utc = excluded.last_seen_utc;
            """;
        cmd.Parameters.AddWithValue("$id", unchecked((long)contentId));
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$world", homeWorld);
        cmd.Parameters.AddWithValue("$seen", nowUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
