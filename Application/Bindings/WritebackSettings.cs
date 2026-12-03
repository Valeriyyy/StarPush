using Database.Models;

namespace Application.Bindings;

/// <summary>
/// A Binding's Writeback settings: stored, or proposed by an edit.
/// </summary>
internal sealed record WritebackSettings(string? KeyColumn, string? KeyField,
    IReadOnlyDictionary<string, FieldDirection> Chosen, IReadOnlyDictionary<string, string> Defaults) {

    public static WritebackSettings Stored(CDCSchema binding, IEnumerable<MappedField> mappings,
        IEnumerable<WritebackDefault> defaults) => new(
        binding.WritebackKeyColumn, binding.WritebackKeySalesforceField,
        mappings.Where(m => m.SalesforceFieldName != KeyMapping.FieldName)
            .ToDictionary(m => m.SalesforceFieldName, m => m.FieldDirection, StringComparer.OrdinalIgnoreCase),
        defaults.ToDictionary(d => d.SalesforceFieldName, d => d.Value, StringComparer.OrdinalIgnoreCase));
}
