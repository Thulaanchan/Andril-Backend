"""Generate transport-only Dart models from the versioned catalogue OpenAPI contract.

No dependencies, endpoints, credentials, authorization or publication decisions are generated.
Unsupported schema changes fail instead of silently producing partial models.
"""
import argparse
import hashlib
import json
from pathlib import Path

root = Path(__file__).resolve().parents[1]
source = root / "contracts/openapi/learning-catalogue.v1.json"
target = root / "contracts/flutter/learning_catalogue_v1.g.dart"
raw = source.read_text(encoding="utf-8").replace("\r\n", "\n").encode("utf-8")
schemas = json.loads(raw)["components"]["schemas"]
lines = ["// GENERATED: scripts/generate-learning-catalogue-models.py; do not edit.",
         "// Contract SHA-256: " + hashlib.sha256(raw).hexdigest(),
         "// Transport DTOs only. Never infer authorization or publication from these values.", ""]
for name, schema in schemas.items():
    properties = schema["properties"]
    if schema["type"] != "object" or set(properties) != set(schema["required"]):
        raise ValueError("Unsupported optional or non-object schema: " + name)
    lines.append("class " + name + " {")
    parsing, encoding = [], []
    for field, definition in properties.items():
        if definition.get("type") == "string":
            kind = "String"
            value = f"json['{field}'] as String"
            encoded = field
        elif definition.get("type") == "integer":
            kind = "int"
            value = f"json['{field}'] as int"
            encoded = field
        elif "$ref" in definition:
            kind = definition["$ref"].split("/")[-1]
            if kind not in schemas:
                raise ValueError("Unknown model: " + kind)
            value = f"{kind}.fromJson(json['{field}'] as Map<String, dynamic>)"
            encoded = f"{field}.toJson()"
        elif definition.get("type") == "array" and definition["items"].get("type") == "string":
            kind = "List<String>"
            value = f"List<String>.unmodifiable((json['{field}'] as List<dynamic>).cast<String>())"
            encoded = field
        elif definition.get("type") == "array" and "$ref" in definition["items"]:
            nested = definition["items"]["$ref"].split("/")[-1]
            if nested not in schemas:
                raise ValueError("Unknown model: " + nested)
            kind = f"List<{nested}>"
            value = (f"List<{nested}>.unmodifiable((json['{field}'] as List<dynamic>)"
                     f".map((value) => {nested}.fromJson(value as Map<String, dynamic>)))")
            encoded = f"{field}.map((value) => value.toJson()).toList()"
        else:
            raise ValueError("Unsupported field: " + field)
        lines.append(f"  final {kind} {field};")
        parsing.append(f"    {field}: {value},")
        encoding.append(f"    '{field}': {encoded},")
    arguments = ", ".join("required this." + field for field in properties)
    lines += [f"  {name}({{{arguments}}});", f"  factory {name}.fromJson(Map<String, dynamic> json) => {name}(",
              *parsing, "  );", "  Map<String, dynamic> toJson() => {", *encoding, "  };", "}", ""]
generated = "\n".join(lines)
parser = argparse.ArgumentParser()
parser.add_argument("--check", action="store_true")
options = parser.parse_args()
if options.check:
    if not target.exists() or target.read_text(encoding="utf-8") != generated:
        raise SystemExit("Generated catalogue models are stale")
else:
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(generated, encoding="utf-8", newline="\n")
print("Catalogue OpenAPI and generated models match")
