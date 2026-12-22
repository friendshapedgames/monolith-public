using Newtonsoft.Json;
using SecretPlanGodot.Configuration;

namespace DATA_ASSEMBLY.DistributableConfig;

[CustomEditor("res://modules/ConfigEditor/Scenes/LocalizationIdAndTranslationEditor.tscn")]
public record struct LocalizationExtensionIdAndTranslation(
    [property: JsonProperty("id")] uint Id,
    [property: JsonProperty("translation")] string Translation);