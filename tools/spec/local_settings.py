SECRET_KEY = "spec-generation-only-not-a-secret"
DEBUG = False
SWAGGER_ENABLED = True
ALLOWED_HOSTS = ["api.example.com"]
CORS_ORIGIN_WHITELIST = ["https://rmm.example.com"]
ADMIN_URL = "admin123/"
MESH_USERNAME = "mesh"
MESH_SITE = "https://mesh.example.com"
MESH_TOKEN_KEY = "0" * 160
REDIS_HOST = "localhost"
TRMM_LOG_TO = "stdout"
DATABASES = {
    "default": {
        "ENGINE": "django.db.backends.postgresql",
        "NAME": "tacticalrmm",
        "USER": "trmm",
        "PASSWORD": "placeholder",
        "HOST": "localhost",
        "PORT": "5432",
    }
}
BETA_API_ENABLED = True
