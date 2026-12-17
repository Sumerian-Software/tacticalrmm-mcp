# Regenerating the Tactical RMM OpenAPI spec

`schema/tacticalrmm-openapi.json` is generated from the Tactical RMM source with drf-spectacular. It is embedded in the server and feeds `trmm_api_search`, `trmm_api_describe`, `trmm_api_get` and `trmm_api_invoke`. To regenerate it for a different Tactical RMM version:

```bash
WORK=$(mktemp -d)
cp -R /path/to/tacticalrmm/api/tacticalrmm "$WORK/tacticalrmm"
cp tools/spec/gen.py tools/spec/urlcheck.py "$WORK/"
cp tools/spec/local_settings.py "$WORK/tacticalrmm/tacticalrmm/local_settings.py"
cd "$WORK"
uv venv --python 3.12 .venv
uv pip install --python .venv -r tacticalrmm/requirements.txt   # drop the uWSGI line if it fails to build
.venv/bin/python gen.py        # writes tacticalrmm-openapi.json next to gen.py
.venv/bin/python urlcheck.py   # lists any served route missing from the spec
```

On macOS the reporting app needs pango (`brew install pango`) and `DYLD_FALLBACK_LIBRARY_PATH=/opt/homebrew/lib`.

`local_settings.py` holds placeholders only. Nothing connects to a database or Redis.

Either copy the result over `schema/tacticalrmm-openapi.json` and rebuild, or point a running server at it with `TRMM_SPEC_FILE`. Risk tiers come from `Modules/TacticalRmm/Catalog/api-overlay.json`; review new operations there.
