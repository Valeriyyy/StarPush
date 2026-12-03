using System.ComponentModel.DataAnnotations.Schema;

namespace Database.Models;

/// <summary>
/// A Binding: the decision that one Entity's change events land in one Target Table.
/// </summary>
/// <remarks>
/// Stored as a row in salesforce.cdc_schemas. The table name predates the term and is misleading — a Binding
/// holds no schema. The Avro Schema it was last seen with hangs off <see cref="AvroSchema"/>, and rotates
/// every time Salesforce changes the Source Object's shape.
/// </remarks>
public class CDCSchema {
    public int Id { get; set; }

    [Column("avro_schema_id")]
    public int AvroSchemaId { get; set; }

    /// <summary>The Entity this Binding is for, e.g. "AccountChangeEvent".</summary>
    [Column("entity_name")]
    public required string EntityName { get; set; }

    /// <summary>The schema-qualified Target Table, e.g. "salesforce.account".</summary>
    [Column("db_schema_full_name")]
    public required string DbSchemaFullName { get; set; }

    [Column("binding_state")]
    public BindingState BindingState { get; set; } = BindingState.Incomplete;

    [Column("soft_delete_enabled")]
    public bool SoftDeleteEnabled { get; set; }

    [Column("soft_delete_column_name")]
    public string? SoftDeleteColumnName { get; set; }

    /// <summary>
    /// When an Active Binding was forced back to Incomplete, or null when it never was or has changed state
    /// since. Set by the worker (a Key Mapping column that lost its unique constraint) and by an edit that
    /// leaves an Active Binding invalid; cleared by any state change.
    /// </summary>
    [Column("forced_incomplete_at")]
    public DateTime? ForcedIncompleteAt { get; set; }

    [Column("sync_direction")]
    public SyncDirection SyncDirection { get; set; } = SyncDirection.Inbound;

    /// <summary>
    /// The Target Column that identifies a row for Writeback: one half of the Writeback Key. Kept when the
    /// Binding goes back to Inbound, so switching to Two-way again restores it.
    /// </summary>
    [Column("writeback_key_column")]
    public string? WritebackKeyColumn { get; set; }

    /// <summary>The Salesforce External ID field that stores <see cref="WritebackKeyColumn"/>.</summary>
    [Column("writeback_key_sf_field")]
    public string? WritebackKeySalesforceField { get; set; }

    public DbAvroSchema? AvroSchema { get; set; }

    /// <summary>
    /// The Salesforce Schema Id of the Avro Schema this Binding was last seen with.
    /// </summary>
    /// <remarks>
    /// Read from the linked Avro Schema rather than stored on the Binding: Salesforce issues a new Schema Id
    /// on every revision, so a copy here would go stale. It was previously a stored column that no query ever
    /// selected, which left it silently null.
    /// </remarks>
    [NotMapped]
    public string? SchemaId => AvroSchema?.SchemaId;

    /// <summary>True when the worker should apply this Binding's events.</summary>
    [NotMapped]
    public bool IsActive => BindingState is BindingState.Active;

    /// <summary>True when the Binding is Two-way.</summary>
    [NotMapped]
    public bool IsTwoWay => SyncDirection is SyncDirection.TwoWay;

    public override string ToString() => $"{Id} {EntityName} -> {DbSchemaFullName} ({BindingState})";
}
