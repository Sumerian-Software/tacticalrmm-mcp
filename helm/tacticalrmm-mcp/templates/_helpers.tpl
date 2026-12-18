{{/*
Expand the name of the chart.
*/}}
{{- define "tacticalrmm-mcp.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Create a default fully qualified app name.
*/}}
{{- define "tacticalrmm-mcp.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{/*
Create chart name and version as used by the chart label.
*/}}
{{- define "tacticalrmm-mcp.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Container image reference. Prefer image.digest (sha256:...) in production;
falls back to repository:tag or Chart.AppVersion when digest is unset.
*/}}
{{- define "tacticalrmm-mcp.image" -}}
{{- if .Values.image.digest -}}
{{- printf "%s@%s" .Values.image.repository .Values.image.digest -}}
{{- else -}}
{{- printf "%s:%s" .Values.image.repository (.Values.image.tag | default .Chart.AppVersion) -}}
{{- end -}}
{{- end -}}

{{/*
Common labels
*/}}
{{- define "tacticalrmm-mcp.labels" -}}
helm.sh/chart: {{ include "tacticalrmm-mcp.chart" . }}
{{ include "tacticalrmm-mcp.selectorLabels" . }}
{{- if .Chart.AppVersion }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
{{- end }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{/*
Selector labels
*/}}
{{- define "tacticalrmm-mcp.selectorLabels" -}}
app.kubernetes.io/name: {{ include "tacticalrmm-mcp.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{/*
Create the name of the service account to use
*/}}
{{- define "tacticalrmm-mcp.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "tacticalrmm-mcp.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{/*
Whether the pod needs a redis connection.
*/}}
{{- define "tacticalrmm-mcp.usesRedis" -}}
{{- if or (eq .Values.tacticalrmm.tokenStore.backend "redis") (eq .Values.tacticalrmm.cache.mode "redis") }}true{{ end }}
{{- end }}

{{/*
Secrets mounted as files under /app/secrets, as a YAML list of
{env, secret, key, file, direct}. direct entries set env to the file path;
the rest set env_FILE.
*/}}
{{- define "tacticalrmm-mcp.secretFiles" -}}
{{- $chartSecret := printf "%s-secret" (include "tacticalrmm-mcp.fullname" .) }}
{{- $t := .Values.tacticalrmm }}
{{- $files := list }}
{{- if include "tacticalrmm-mcp.usesRedis" . }}
{{- if $t.redis.existingSecret }}
{{- $files = append $files (dict "env" "TRMM_REDIS_CONNECTION" "secret" $t.redis.existingSecret "key" $t.redis.existingSecretKey "file" "trmm_redis_connection") }}
{{- else if or $t.redis.connection $t.redisConnection }}
{{- $files = append $files (dict "env" "TRMM_REDIS_CONNECTION" "secret" $chartSecret "key" "trmm_redis_connection" "file" "trmm_redis_connection") }}
{{- end }}
{{- end }}
{{- if .Values.dcrInitialAccessToken }}
{{- $files = append $files (dict "env" "MCP_DCR_INITIAL_ACCESS_TOKEN" "secret" $chartSecret "key" "mcp_dcr_initial_access_token" "file" "mcp_dcr_initial_access_token") }}
{{- end }}
{{- if $t.webhook.existingSecret }}
{{- $files = append $files (dict "env" "TRMM_WEBHOOK_SECRET" "secret" $t.webhook.existingSecret "key" $t.webhook.existingSecretKey "file" "trmm_webhook_secret") }}
{{- else if $t.webhook.secret }}
{{- $files = append $files (dict "env" "TRMM_WEBHOOK_SECRET" "secret" $chartSecret "key" "trmm_webhook_secret" "file" "trmm_webhook_secret") }}
{{- end }}
{{- if $t.clientCredentials.enabled }}
{{- $ccSecret := default $chartSecret $t.clientCredentials.existingSecret }}
{{- $files = append $files (dict "env" "MCP_SERVICE_CLIENT_SECRET" "secret" $ccSecret "key" "mcp_service_client_secret" "file" "mcp_service_client_secret") }}
{{- $files = append $files (dict "env" "TRMM_SERVICE_API_KEY" "secret" $ccSecret "key" "trmm_service_api_key" "file" "trmm_service_api_key") }}
{{- end }}
{{- if $t.dataProtection.secret.existingSecret }}
{{- $files = append $files (dict "env" "TRMM_DPKEY_SECRET" "secret" $t.dataProtection.secret.existingSecret "key" $t.dataProtection.secret.existingSecretKey "file" "dpkey_secret") }}
{{- else if not (or $t.dataProtection.certificate.existingSecret $t.dataProtection.unencrypted) }}
{{- fail "tacticalrmm.dataProtection.secret.existingSecret (or dataProtection.certificate.existingSecret) is required: the server refuses to start with an unencrypted key ring" }}
{{- end }}
{{- with $t.dataProtection.certificate }}
{{- if .existingSecret }}
{{- $files = append $files (dict "env" "TRMM_DPKEY_CERT_FILE" "secret" .existingSecret "key" .certKey "file" "dpkey_cert.pfx" "direct" true) }}
{{- if .passwordKey }}
{{- $files = append $files (dict "env" "TRMM_DPKEY_CERT_PASSWORD" "secret" .existingSecret "key" .passwordKey "file" "dpkey_cert_password") }}
{{- end }}
{{- end }}
{{- end }}
{{- toYaml $files }}
{{- end }}

{{/*
TCP port of the Tactical RMM API, from tacticalrmm.url.
*/}}
{{- define "tacticalrmm-mcp.apiPort" -}}
{{- $u := urlParse (required "tacticalrmm.url is required" .Values.tacticalrmm.url) }}
{{- $parts := splitList ":" $u.host }}
{{- if gt (len $parts) 1 }}{{ last $parts }}{{ else if eq $u.scheme "http" }}80{{ else }}443{{ end }}
{{- end }}
