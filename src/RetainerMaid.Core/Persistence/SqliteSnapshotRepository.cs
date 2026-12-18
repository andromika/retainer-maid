using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Persistence;

public sealed class SqliteSnapshotRepository : ISnapshotRepository
{
    private const int CurrentSchemaVersion = 1;

    private readonly string _connectionString;
    private readonly Lock _gate = new();
    private SqliteConnection? _connection;
    private bool _disposed;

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
                        is_available, access_mode, capabilities, retainer_id, is_paid_retainer, captured_at_utc
                    ) VALUES (
                        $charId, $containerId, $displayName, $containerType, $capacity,
                        $isAvailable, $accessMode, $capabilities, $retainerId, $isPaidRetainer, $capturedAt
                    )
                    ON CONFLICT(character_content_id, container_id) DO UPDATE SET
                        display_name = excluded.display_name,
                        container_type = excluded.container_type,
                        capacity = excluded.capacity,
                        is_available = excluded.is_available,
                        access_mode = excluded.access_mode,
                        capabilities = excluded.capabilities,
                        retainer_id = excluded.retainer_id,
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
                    is_available, access_mode, capabilities, retainer_id, is_paid_retainer, captured_at_utc
                ) VALUES (
                    $charId, $containerId, $displayName, $containerType, $capacity,
                    $isAvailable, $accessMode, $capabilities, $retainerId, $isPaidRetainer, NULL
                )
                ON CONFLICT(character_content_id, container_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    container_type = excluded.container_type,
                    capacity = excluded.capacity,
                    is_available = excluded.is_available,
                    access_mode = excluded.access_mode,
                    capabilities = excluded.capabilities,
                    retainer_id = excluded.retainer_id,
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
                           access_mode, capabilities, retainer_id, is_paid_retainer, captured_at_utc
                    FROM containers
                    WHERE character_content_id = $charId
                    ORDER BY container_type, display_name;
                    """;
                containerCmd.Parameters.AddWithValue("$charId", unchecked((long)characterContentId));

                using var reader = containerCmd.ExecuteReader();
                while (reader.Read())
                {
                    var containerId = reader.GetString(0);
                    DateTimeOffset? capturedAt = reader.IsDBNull(9)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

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
                        IsPaidRetainer = reader.IsDBNull(8) ? null : reader.GetInt32(8) != 0,
                        CapturedAtUtc = capturedAt,
                        IsLiveCapture = false,
                        Items = itemsByContainer.TryGetValue(containerId, out var items) ? items : [],
                    });
                }
            }

            return snapshots;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _connection?.Dispose();
            _connection = null;
        }
    }

    private SqliteConnection EnsureOpenConnection()
    {
        if (_connection is not null)
        {
            return _connection;
        }

        _connection = new SqliteConnection(_connectionString);
        _connection.Open();
        return _connection;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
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
        markCmd.Parameters.AddWithValue("$v", CurrentSchemaVersion);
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
