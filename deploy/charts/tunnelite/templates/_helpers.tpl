{{- define "tunnelite.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "tunnelite.fullname" -}}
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

{{- define "tunnelite.labels" -}}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
app.kubernetes.io/name: {{ include "tunnelite.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{- define "tunnelite.selectorLabels" -}}
app.kubernetes.io/name: {{ include "tunnelite.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "tunnelite.dnsSecret" -}}
{{- if .Values.cloudflare.existingSecret }}
{{- .Values.cloudflare.existingSecret }}
{{- else }}
{{- printf "%s-dns" (include "tunnelite.fullname" .) }}
{{- end }}
{{- end }}

{{- define "tunnelite.domain" -}}
{{- $domain := required "domain is required" .Values.domain }}
{{- if and $domain (not (regexMatch "^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+$" $domain)) }}
{{- fail "domain must be a DNS name" }}
{{- end }}
{{- $domain }}
{{- end -}}

{{- define "tunnelite.email" -}}
{{- $email := required "email is required" .Values.email }}
{{- if and $email (not (regexMatch "^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\\.[A-Za-z]{2,}$" $email)) }}
{{- fail "email must be an email address" }}
{{- end }}
{{- $email }}
{{- end -}}

{{- define "tunnelite.serverImage" -}}
{{- printf "%s:%s" .Values.image.repository (.Values.image.tag | default .Chart.AppVersion) -}}
{{- end }}

{{- define "tunnelite.caddyImage" -}}
{{- printf "%s:%s" .Values.caddy.image.repository (.Values.caddy.image.tag | default .Chart.AppVersion) -}}
{{- end }}
