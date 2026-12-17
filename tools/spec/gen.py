import inspect
import json
import os
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE / "tacticalrmm"))
os.environ.setdefault("DJANGO_SETTINGS_MODULE", "tacticalrmm.settings")

import django  # noqa: E402

django.setup()

from drf_spectacular.generators import SchemaGenerator  # noqa: E402
from drf_spectacular.openapi import AutoSchema  # noqa: E402
from drf_spectacular.renderers import OpenApiJsonRenderer  # noqa: E402
from rest_framework.serializers import BaseSerializer  # noqa: E402

AUTH_SCHEMES = {
    "knox.auth.TokenAuthentication": "KnoxToken",
    "tacticalrmm.auth.APIAuthentication": "API Key Auth",
    "rest_framework.authentication.TokenAuthentication": "AgentToken",
    "rest_framework.authentication.SessionAuthentication": "SessionCookie",
}

SECURITY_SCHEMES = {
    "KnoxToken": {
        "type": "apiKey",
        "in": "header",
        "name": "Authorization",
        "description": "Knox user token from /v2/login/ or /accounts/ssoproviders/token/, sent as 'Token <token>'.",
    },
    "API Key Auth": {"type": "apiKey", "in": "header", "name": "X-API-KEY"},
    "AgentToken": {
        "type": "apiKey",
        "in": "header",
        "name": "Authorization",
        "description": "Agent-only DRF token, sent as 'Token <token>'. Not usable by people.",
    },
    "MonToken": {
        "type": "apiKey",
        "in": "header",
        "name": "X-Mon-Token",
        "description": "Server MON_TOKEN setting; only for the monitoring status endpoint.",
    },
    "SessionCookie": {
        "type": "apiKey",
        "in": "cookie",
        "name": "sessionid",
        "description": "Django session established by the allauth SSO flow; unsafe methods also need the csrftoken cookie and X-CSRFToken header.",
    },
}

DATA_KEY_RES = [
    (re.compile(r"""request\.data\[\s*["'](\w+)["']\s*\]"""), True),
    (re.compile(r"""request\.data\.get\(\s*["'](\w+)["']"""), False),
    (re.compile(r"""["'](\w+)["']\s+(?:not\s+)?in\s+request\.data\b"""), False),
]
QUERY_KEY_RES = [
    re.compile(r"""request\.query_params\.get\(\s*["'](\w+)["']"""),
    re.compile(r"""request\.query_params\[\s*["'](\w+)["']\s*\]"""),
    re.compile(r"""request\.GET\.get\(\s*["'](\w+)["']"""),
    re.compile(r"""["'](\w+)["']\s+(?:not\s+)?in\s+request\.query_params\b"""),
]
SERIALIZER_RE = re.compile(r"""((?:self\.)?\w*Serializer)\(\s*(?:[^()]*?,\s*)?data\s*=\s*request\.data""")


def pascal(s):
    return "".join(p[:1].upper() + p[1:] for p in re.split(r"[^A-Za-z0-9]+", s) if p)


def view_handler(view, method):
    action = getattr(view, "action", None)
    handler = getattr(view, action, None) if action else None
    if handler is None:
        handler = getattr(view, method.lower(), None)
    if handler is None:
        return None, None
    func = getattr(handler, "__func__", handler)
    if type(view).__qualname__.endswith("WrappedAPIView"):
        for cell in func.__closure__ or ():
            c = cell.cell_contents
            if inspect.isfunction(c) and not c.__module__.startswith("rest_framework"):
                return c, c
    return func, None


def dotted_view(view, wrapped):
    if wrapped is not None:
        return f"{wrapped.__module__}.{wrapped.__qualname__}"
    cls = type(view)
    return f"{cls.__module__}.{cls.__qualname__}"


def source_of(func):
    try:
        return inspect.getsource(func)
    except (OSError, TypeError):
        return ""


_orig_get_request_serializer = AutoSchema.get_request_serializer
_orig_get_operation = AutoSchema.get_operation


def get_request_serializer(self):
    ser = _orig_get_request_serializer(self)
    if ser is not None or self.method not in ("POST", "PUT", "PATCH"):
        return ser
    func, _ = view_handler(self.view, self.method)
    src = source_of(func) if func else ""
    m = SERIALIZER_RE.search(src)
    if not m:
        return None
    name = m.group(1)
    if name.startswith("self."):
        cls = getattr(self.view, name[5:], None)
    else:
        cls = (func.__globals__ or {}).get(name)
    if inspect.isclass(cls) and issubclass(cls, BaseSerializer):
        return cls
    return None


def get_operation(self, path, path_regex, path_prefix, method, registry):
    op = _orig_get_operation(self, path, path_regex, path_prefix, method, registry)
    if op is None:
        return op
    view = self.view
    func, wrapped = view_handler(view, method)
    src = source_of(func) if func else ""
    op["x-trmm-view"] = dotted_view(view, wrapped)
    op["x-trmm-permissions"] = [type(p).__name__ for p in view.get_permissions()]
    schemes = []
    for a in view.get_authenticators():
        key = f"{type(a).__module__}.{type(a).__qualname__}"
        if key in AUTH_SCHEMES:
            schemes.append(AUTH_SCHEMES[key])
    op["security"] = [{s: []} for s in dict.fromkeys(schemes)]
    if "AllowAny" in op["x-trmm-permissions"]:
        op["security"] = []
    doc = func.__doc__ if func else None
    if not doc and wrapped is None:
        doc = type(view).__dict__.get("__doc__")
    doc = inspect.cleandoc(doc) if doc else None
    op["_meta"] = {
        "name": wrapped.__name__ if wrapped else type(view).__name__,
        "function": wrapped is not None,
        "action": getattr(view, "action", None),
        "doc": doc if doc and "Copyright (c)" not in doc else None,
    }
    if "requestBody" not in op and method.upper() in ("POST", "PUT", "PATCH", "DELETE"):
        keys = {}
        for rx, required in DATA_KEY_RES:
            for k in rx.findall(src):
                keys[k] = keys.get(k, False) or required
        if keys or "request.data" in src:
            op["_meta"]["data_keys"] = keys
    qkeys = []
    for rx in QUERY_KEY_RES:
        qkeys += rx.findall(src)
    if qkeys:
        existing = {p["name"] for p in op.get("parameters", []) if p.get("in") == "query"}
        op.setdefault("parameters", [])
        for k in dict.fromkeys(qkeys):
            if k not in existing:
                op["parameters"].append({"in": "query", "name": k, "schema": {"type": "string"}, "required": False})
    return op


_orig_get_serializer_name = AutoSchema._get_serializer_name
_component_owner = {}


def _get_serializer_name(self, serializer, direction, bypass_extensions=False):
    name = _orig_get_serializer_name(self, serializer, direction, bypass_extensions)
    cls = serializer.__class__
    if "." in cls.__qualname__:
        name = cls.__qualname__.split(".")[0] + name
    ident = f"{cls.__module__}.{cls.__qualname__}"
    owner = _component_owner.setdefault(name, ident)
    if owner != ident:
        name = pascal(cls.__module__.replace(".serializers", "").replace(".views", "")) + name
        _component_owner.setdefault(name, ident)
    return name


AutoSchema._get_serializer_name = _get_serializer_name
AutoSchema.get_request_serializer = get_request_serializer
AutoSchema.get_operation = get_operation

schema = SchemaGenerator().get_schema(request=None, public=True)
doc = json.loads(OpenApiJsonRenderer().render(schema))

METHODS = ("get", "post", "put", "patch", "delete")
VERBS = {"Get", "Add", "Update", "Delete", "Edit", "Create", "List", "Post", "Put", "Patch", "Remove", "Retrieve"}
METHOD_VERB = {"get": "Get", "post": "Create", "put": "Update", "patch": "Update", "delete": "Delete"}
ACTION_VERB = {"list": "List", "retrieve": "Get", "create": "Create", "update": "Update", "partial_update": "Partially update", "destroy": "Delete"}


def tag_for(path):
    segs = [s for s in path.split("/") if s]
    if not segs:
        return "core"
    if segs[0] == "api" and len(segs) > 1 and segs[1] in ("v3", "v4"):
        return "AgentAPI"
    if segs[0] == "_allauth" or (segs[0] == "accounts" and len(segs) > 1 and segs[1] in ("ssoproviders", "oidc")):
        return "sso"
    if segs[0] in ("v2", "logout", "logoutall"):
        return "accounts"
    if segs[0] == "beta":
        return "beta"
    return segs[0]


def words(name):
    name = re.sub(r"(View|ViewSet|APIView)$", "", name)
    if "_" in name or name.islower():
        return [w for w in name.split("_") if w]
    return re.findall(r"[A-Z]+(?=[A-Z][a-z]|\d|$)|[A-Z]?[a-z]+|\d+", name)


def summarize(meta, method, path):
    if meta.get("doc"):
        first = meta["doc"].strip().splitlines()[0].strip().rstrip(".")
        if 3 < len(first) <= 120:
            return first
    w = words(meta["name"])
    action = meta.get("action")
    if action in ACTION_VERB:
        noun = " ".join(w).lower()
        return f"{ACTION_VERB[action]} {noun}"
    if action:
        return " ".join(words(action)).capitalize() + f" ({' '.join(w).lower()})"
    if w and w[0] == "Get" and not meta.get("function"):
        i = 0
        while i < len(w) - 1 and w[i] in VERBS:
            i += 1
        lead, noun = set(w[:i]), " ".join(w[i:]).lower()
        if method == "get":
            verb = "Get"
        elif method == "delete":
            verb = "Delete"
        elif method == "post":
            verb = "Create" if lead & {"Add", "Create"} else "Query"
        else:
            verb = "Update" if lead & {"Update", "Edit"} else "Query"
        return f"{verb} {noun}"
    text = " ".join(w)
    return text[:1].upper() + text[1:].lower() if text else path


def operation_id(method, path):
    parts = []
    for seg in (s for s in path.split("/") if s):
        m = re.fullmatch(r"\{(\w+)\}", seg)
        parts.append(f"by_{m.group(1)}" if m else re.sub(r"\W+", "_", seg.strip("_")))
    return "_".join([method] + parts) if parts else f"{method}_root"


paths = doc["paths"]
paths.pop("/api/schema/", None)
# GetSoftware is also routed at /software/ for GET only; its post/put need agent_id and fail there.
for m in ("post", "put"):
    paths["/software/"].pop(m, None)
schemas = doc["components"].setdefault("schemas", {})

paths["/_allauth/browser/v1/config/"] = {
    "get": {
        "operationId": "sso_allauth_config_retrieve",
        "description": "django-allauth headless config for the browser client; lists the configured OIDC providers.",
        "security": [],
        "responses": {"200": {"description": "allauth headless configuration"}},
        "x-trmm-view": "allauth.headless.base.views.ConfigView",
        "x-trmm-permissions": [],
        "_meta": {"name": "ConfigView", "doc": "Get SSO (allauth) configuration and providers"},
    }
}
schemas["AllauthProviderRedirectRequest"] = {
    "type": "object",
    "properties": {
        "provider": {"type": "string", "description": "SocialApp provider_id (the OIDC provider slug)"},
        "callback_url": {"type": "string", "description": "Frontend URL allauth redirects to after login, e.g. https://<web host>/account/provider/callback"},
        "process": {"type": "string", "enum": ["login", "connect"]},
    },
    "required": ["provider", "callback_url", "process"],
}
paths["/_allauth/browser/v1/auth/provider/redirect/"] = {
    "post": {
        "operationId": "sso_allauth_provider_redirect_create",
        "description": "Starts the OIDC login: responds 302 to the identity provider. Browser form post; needs the csrftoken cookie and matching csrfmiddlewaretoken field.",
        "security": [],
        "requestBody": {
            "required": True,
            "content": {
                "application/x-www-form-urlencoded": {"schema": {"$ref": "#/components/schemas/AllauthProviderRedirectRequest"}}
            },
        },
        "responses": {"302": {"description": "Redirect to the identity provider"}},
        "x-trmm-view": "allauth.headless.socialaccount.views.RedirectToProviderView",
        "x-trmm-permissions": [],
        "_meta": {"name": "RedirectToProviderView", "doc": "Start SSO login redirect to identity provider"},
    }
}
paths["/accounts/oidc/{provider_id}/login/callback/"] = {
    "get": {
        "operationId": "sso_oidc_login_callback_retrieve",
        "description": "OIDC redirect URI registered at the identity provider. Completes login, sets the Django session and redirects to the frontend.",
        "parameters": [
            {"in": "path", "name": "provider_id", "required": True, "schema": {"type": "string"}},
            {"in": "query", "name": "code", "required": False, "schema": {"type": "string"}},
            {"in": "query", "name": "state", "required": False, "schema": {"type": "string"}},
        ],
        "security": [],
        "responses": {"302": {"description": "Redirect to the frontend callback URL"}},
        "x-trmm-view": "allauth.socialaccount.providers.openid_connect.views.callback",
        "x-trmm-permissions": [],
        "_meta": {"name": "callback", "doc": "OIDC login callback"},
    }
}

paths["/core/v2/status/"] = {
    "get": {
        "operationId": "core_v2_status",
        "description": "Server health for external monitoring. Plain Django view authenticated only by the MON_TOKEN setting in the X-Mon-Token header.",
        "security": [{"MonToken": []}],
        "responses": {"200": {"description": "Server health JSON"}},
        "x-trmm-view": "core.views.status_v2",
        "x-trmm-permissions": [],
        "_meta": {"name": "status_v2", "doc": "Get server health status (monitoring token)"},
    }
}
schemas["MonitoringStatusRequest"] = {
    "type": "object",
    "properties": {"auth": {"type": "string", "description": "MON_TOKEN value"}},
    "required": ["auth"],
}
paths["/core/status/"] = {
    "post": {
        "operationId": "core_status",
        "deprecated": True,
        "description": "Deprecated server health endpoint for external monitoring; MON_TOKEN is sent in the body as auth.",
        "security": [],
        "requestBody": {
            "required": True,
            "content": {"application/json": {"schema": {"$ref": "#/components/schemas/MonitoringStatusRequest"}}},
        },
        "responses": {"200": {"description": "Server health JSON"}},
        "x-trmm-view": "core.views.status",
        "x-trmm-permissions": [],
        "_meta": {"name": "status", "doc": "Get server health status (deprecated, token in body)"},
    }
}

SUMMARY_OVERRIDES = {
    ("post", "/accounts/ssoproviders/token/"): "Exchange SSO login session for a Knox API token",
    ("post", "/v2/login/"): "Log in with username, password and TOTP; returns a Knox token",
    ("post", "/v2/checkcreds/"): "Check username and password before TOTP login",
    ("post", "/logout/"): "Log out (revoke current Knox token)",
    ("post", "/logoutall/"): "Log out all sessions (revoke all Knox tokens of the user)",
    ("post", "/agents/actions/bulk/"): "Bulk action on agents: run command, run script, or scan/install Windows updates",
    ("get", "/agents/bulkrecovery/"): "Bulk recover agents",
    ("post", "/agents/update/"): "Update agent software on selected agents",
    ("post", "/agents/installer/"): "Generate agent installer",
    ("post", "/agents/maintenance/bulk/"): "Set maintenance mode for a client, site or agents",
    ("post", "/agents/{agent_id}/cmd/"): "Send a shell command to an agent",
    ("post", "/agents/{agent_id}/runscript/"): "Run a script on an agent",
    ("post", "/agents/{agent_id}/reboot/"): "Reboot agent now",
    ("patch", "/agents/{agent_id}/reboot/"): "Schedule agent reboot",
    ("post", "/agents/{agent_id}/shutdown/"): "Shut down agent",
    ("post", "/agents/{agent_id}/wol/"): "Send Wake-on-LAN to agent",
    ("post", "/agents/{agent_id}/wmi/"): "Refresh agent system info (WMI)",
    ("post", "/agents/{agent_id}/recover/"): "Recover agent (restart agent or mesh service)",
    ("get", "/agents/{agent_id}/meshcentral/"): "Get MeshCentral control, terminal and file URLs for agent",
    ("post", "/agents/{agent_id}/meshcentral/"): "Recover MeshCentral agent",
    ("get", "/agents/{agent_id}/meshcentral/recover/"): "Get MeshCentral control, terminal and file URLs for agent",
    ("post", "/agents/{agent_id}/meshcentral/recover/"): "Recover MeshCentral agent",
    ("get", "/agents/{agent_id}/processes/"): "List agent processes",
    ("delete", "/agents/{agent_id}/processes/{pid}/"): "Kill process on agent",
    ("get", "/agents/{agent_id}/ping/"): "Ping agent",
    ("get", "/agents/{agent_id}/{port}/webvnc/"): "Get web VNC URL for agent",
    ("delete", "/agents/{agent_id}/"): "Delete (uninstall) agent",
    ("get", "/clients/deployments/"): "List deployments",
    ("post", "/clients/deployments/"): "Create deployment",
    ("delete", "/clients/deployments/{id}/"): "Delete deployment",
    ("get", "/clients/{uid}/deploy/"): "Download agent installer for a deployment link",
    ("post", "/checks/{agent_id}/run/"): "Run all checks on agent",
    ("post", "/scripts/{agent_id}/test/"): "Test-run script content on agent",
    ("post", "/core/serverscript/test/"): "Test-run a script on the TRMM server",
    ("post", "/core/webtermperms/"): "Check web terminal permission",
    ("post", "/software/{agent_id}/"): "Install software (chocolatey) on agent",
    ("put", "/software/{agent_id}/"): "Refresh installed software list on agent",
    ("post", "/software/{agent_id}/uninstall/"): "Uninstall software from agent",
    ("post", "/services/{agent_id}/{svcname}/"): "Start, stop or restart a Windows service",
    ("put", "/services/{agent_id}/{svcname}/"): "Change Windows service start type",
    ("get", "/services/{agent_id}/{svcname}/"): "Get Windows service details",
    ("post", "/winupdate/{agent_id}/install/"): "Install approved Windows updates on agent",
    ("post", "/winupdate/{agent_id}/scan/"): "Scan agent for Windows updates",
    ("post", "/tasks/{id}/run/"): "Run automated task now",
    ("post", "/core/urlaction/run/test/"): "Test URL action",
    ("patch", "/core/urlaction/run/"): "Run URL action",
}

seen_ids = set()
for path, item in paths.items():
    tag = tag_for(path)
    for method in METHODS:
        op = item.get(method)
        if not op:
            continue
        meta = op.pop("_meta", {"name": "", "doc": None})
        op["tags"] = [tag]
        op["summary"] = SUMMARY_OVERRIDES.get((method, path)) or summarize(meta, method, path)
        if meta.get("doc") and "description" not in op:
            op["description"] = meta["doc"]
        if tag == "AgentAPI":
            op["summary"] = "[Agent only] " + op["summary"]
            note = "Agent-facing endpoint authenticated by the agent's own token; not for user or MCP use."
            op["description"] = f"{note}\n\n{op['description']}" if op.get("description") else note
        if tag == "beta":
            op["x-trmm-requires-setting"] = "BETA_API_ENABLED"
        if "data_keys" in meta:
            name = pascal(op["operationId"]) + "Request"
            keys = meta["data_keys"]
            sch = {
                "type": "object",
                "description": "Inferred from the fields the view reads from request.data; types are not declared in the source.",
                "properties": {k: {} for k in keys},
                "additionalProperties": True,
            }
            req = [k for k, r in keys.items() if r]
            if req:
                sch["required"] = req
            schemas[name] = sch
            op["requestBody"] = {
                "required": bool(req),
                "content": {"application/json": {"schema": {"$ref": f"#/components/schemas/{name}"}}},
            }
        oid = operation_id(method, path)
        assert oid not in seen_ids, oid
        op["operationId"] = oid
        seen_ids.add(oid)

for path, item in paths.items():
    ops = [(m, item[m]) for m in METHODS if m in item]
    counts = {}
    for _, o in ops:
        counts[o["summary"]] = counts.get(o["summary"], 0) + 1
    for m, o in ops:
        if counts[o["summary"]] > 1:
            o["summary"] += f" ({m.upper()})"

doc["servers"] = [{"url": "/"}]
doc["components"]["securitySchemes"] = SECURITY_SCHEMES
doc["paths"] = dict(sorted(paths.items()))
tag_names = sorted({o["tags"][0] for i in paths.values() for m, o in i.items() if m in METHODS})
doc["tags"] = [{"name": t} for t in tag_names]

out = HERE / "tacticalrmm-openapi.json"
out.write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n")
print(f"wrote {out}")
