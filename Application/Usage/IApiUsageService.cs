using Salesforce.Usage;

namespace Application.Usage;

/// <summary>API Usage and API Share for the UI.</summary>
public interface IApiUsageService {
    /// <summary>
    /// What is known now. When the reading is old, also asks Salesforce for a new one without waiting for it, so a
    /// later read has it. Call it only for someone looking: asking costs the org a request.
    /// </summary>
    ApiUsageSnapshot Read();

    /// <summary>Forgets everything, on Disconnect.</summary>
    void Clear();
}
