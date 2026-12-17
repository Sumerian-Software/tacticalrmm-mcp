import json, os, re, sys
sys.path.insert(0, "tacticalrmm")
os.environ["DJANGO_SETTINGS_MODULE"] = "tacticalrmm.settings"
import django
django.setup()
from django.urls import get_resolver, URLPattern, URLResolver

def walk(pats, prefix=""):
    for p in pats:
        if isinstance(p, URLResolver):
            yield from walk(p.url_patterns, prefix + str(p.pattern))
        else:
            yield prefix + str(p.pattern), p.callback

spec = set(json.load(open("tacticalrmm-openapi.json"))["paths"])
def norm(s):
    s = re.sub(r"<(?:\w+:)?(\w+)>", r"{\1}", s)
    s = re.sub(r"\(\?P<(\w+)>[^)]*\)", r"{\1}", s)
    return "/" + s.lstrip("^").rstrip("$").replace("\\.", ".")
specn = {re.sub(r"\{\w+\}", "{}", p) for p in spec}
for raw, cb in walk(get_resolver().url_patterns):
    n = norm(raw)
    if re.sub(r"\{\w+\}", "{}", n) not in specn:
        print("MISSING", n, getattr(cb, "__module__", ""), getattr(cb, "__name__", ""))
