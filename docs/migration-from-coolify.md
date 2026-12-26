# Migración Coolify → Aethra

Guía para mover tus proyectos de Coolify (y, si los usas, Traefik, Uptime Kuma y Beszel) a Aethra. No hay importador automático: se migra **un proyecto cada vez**, con Coolify sirviendo el tráfico hasta que cambias el DNS.

> **Qué está comprobado.** `CoolifyMigrationGuideTests` extrae los `curl` de este documento y los ejecuta en orden contra la API real y un PostgreSQL. Si una ruta o un campo cambia, la prueba falla. En esa prueba el satélite, Cloudflare y el clonado de Git son simulados. Los comandos de `docker` y los pasos en Coolify, GitHub y el panel **no** están automatizados.

## Conceptos: qué equivale a qué

No hay equivalencia uno a uno. Aethra separa *qué* se construye de *para quién* y *dónde* corre:

```text
Project ─┬─ Template   repositorio, rama, build y servicios que lo componen
         ├─ Client     para quién se despliega
         └─ Instance = Template + Client + entorno + VM   (lo que de verdad corre)
```

| En Coolify | En Aethra | Diferencia |
|---|---|---|
| Project | `Project` | Solo agrupa. |
| Application | `Template` + `Instance` | El repositorio y el build van en el Template. El dominio, las variables y la VM, en la Instance. |
| Environment (dentro del proyecto) | Entorno del catálogo global | Se define una vez en `/settings/environments`. Cada Instance elige uno. |
| *(no existe)* | `Client` | Obligatorio. Si no tienes varios clientes, crea uno solo para ti. |
| Server | `Vm` con satélite | El satélite abre la conexión hacia la central; no hace falta abrir puertos. |
| Database / Resource | `ManagedService` + `ServiceBinding` | El binding crea la base y el usuario, e inyecta las variables en la Instance. |
| Environment variable | Variable de entorno | Puede ir en `project`, `template`, `client` o `instance`. |
| Variable secreta | Secreto | Endpoint propio. Aethra nunca devuelve su valor. |
| Domain (FQDN) | Dominio propio de la Instance | Exige un dominio base activo (paso 0.6). |
| Uptime Kuma | `Monitor` | El despliegue ya crea uno para la raíz de cada dominio. |

## 0. Preparación (una sola vez)

### 0.1 Instala Aethra

Sigue «Con Docker» en el [README](../README.es.md). El compose publica la API en el puerto 5080 y el panel en el 3000, así que puede convivir con Coolify, que conserva el 80 y el 443.

El compose **no** publica el 80 ni el 443. Para recibir tráfico público pon delante un Cloudflare Tunnel u otro proxy que apunte al 5080. Lo ves en [topologías de despliegue](deployment-topologies.md).

**Fija el host del panel** antes de servir aplicaciones, con `Panel__Hosts__0` (el mismo documento explica dónde). Sin él, Aethra responde a `/api`, `/auth` y `/webhooks` en *todos* los dominios, también en los de tus aplicaciones.

### 0.2 Prepara la terminal

Ejecuta los comandos en la VM de la central, en una sola sesión de `bash`. Necesitas `curl` y `jq`. Cada paso guarda los identificadores que usa el siguiente. `umask 077` evita que otros usuarios de la máquina lean el archivo de sesión.

```bash
umask 077
AETHRA='http://localhost:5080'
AETHRA_EMAIL='admin@aethra.local'
```

Escribe las credenciales sin que queden en el historial:

```bash
read -rsp 'Contraseña de Aethra: ' AETHRA_PASSWORD
read -rsp 'Token de Cloudflare: ' CF_API_TOKEN
```

El token de Cloudflare necesita `Zone:Read` y `DNS:Edit`, solo en tu zona.

### 0.3 Inicia sesión

```bash
curl -fsS -c aethra-cookies.txt -X POST "$AETHRA/auth/login" \
  -H 'Content-Type: application/json' \
  -d '{"email": "'"$AETHRA_EMAIL"'", "password": "'"$AETHRA_PASSWORD"'"}'
```

Los demás comandos usan esa sesión con `-b aethra-cookies.txt`. El archivo da los mismos permisos que tu usuario: **bórralo al terminar**.

- **Usa la sesión, no una API key.** Hoy la API REST responde 401 a las API keys; solo sirven para `/mcp`.
- Si tu usuario tiene 2FA, la respuesta trae `requires_totp` y un `totp_token`. Envía `totp_token` y el código, en `code`, a `/auth/login/totp` con el mismo `-c aethra-cookies.txt`.

### 0.4 Registra la VM

```bash
VM_ID=$(curl -fsS -X POST "$AETHRA/api/vms" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"name": "VM principal", "slug": "vm-principal"}' | jq -r .vmId)
```

Falta instalar el satélite: abre la VM en `/vms`, copia el comando de instalación y ejecútalo en ella. No sigas hasta verla conectada. Todo lo que se despliega pasa por el satélite, **también en la VM de la central**.

> **Empieza por la VM de la central.** El proxy de Aethra llega a las aplicaciones por el nombre del contenedor, y eso solo funciona en la misma red de Docker. Para servir desde otra VM hace falta un Cloudflare Tunnel propio de esa VM; se configura en `/cloudflare/tunnel`.

### 0.5 Crea el entorno

El catálogo empieza vacío y una Instance no puede usar un entorno que no esté en él:

```bash
curl -fsS -X POST "$AETHRA/api/settings/environments" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"slug": "production", "displayName": "Producción"}'
```

Repítelo con `staging` si lo tenías en Coolify.

### 0.6 Configura el dominio base

Con un dominio base activo, cada Instance nueva recibe un hostname automático: `{template}-{client}-{entorno}.{dominio base}`. Sirve para probar la aplicación sin tocar el dominio real. Configúralo **antes** de crear instancias, porque el hostname se asigna al crearlas.

```bash
BASE_DOMAIN_ID=$(curl -fsS -X POST "$AETHRA/api/settings/domains" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"hostname": "apps.miproyecto.com"}' | jq -r .id)

curl -fsS -X POST "$AETHRA/api/settings/domains/$BASE_DOMAIN_ID/activate" \
  -b aethra-cookies.txt
```

Crea ahora el registro DNS `*.apps.miproyecto.com` hacia tu Aethra. Cuando resuelva, confírmalo. Aethra no lo comprueba por ti, y sin esta marca rechaza los dominios propios:

```bash
curl -fsS -X POST "$AETHRA/api/settings/domains/$BASE_DOMAIN_ID/wildcard-configured" \
  -b aethra-cookies.txt
```

### 0.7 Conecta la zona de Cloudflare

El `zoneId` está en la página de la zona, en el panel de Cloudflare.

```bash
CF_ZONE_ID='0123456789abcdef0123456789abcdef'

ZONE_ID=$(curl -fsS -X POST "$AETHRA/api/cloudflare/zones" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"zoneId": "'"$CF_ZONE_ID"'", "apiToken": "'"$CF_API_TOKEN"'"}' | jq -r .id)

curl -fsS -X POST "$AETHRA/api/cloudflare/zones/$ZONE_ID/sync" \
  -b aethra-cookies.txt
```

Registrar la zona no trae sus registros; los trae `sync`. Ninguno de los dos cambia nada en Cloudflare.

## 1. Por cada proyecto

### 1.1 Haz inventario en Coolify

| Dato en Coolify | Dónde va en Aethra |
|---|---|
| Repositorio y rama | Template: `gitRepoUrl`, `branch` |
| Base directory y watch paths | Template: `baseDirectory`, `watchPaths` |
| Dockerfile y puerto expuesto | Servicio del Template: `dockerfilePath`, `port` |
| Volúmenes | Servicio del Template: `volumes` |
| Variables de build y de runtime | `/api/env-vars`, con `isBuildTime` e `isRuntime` |
| Variables secretas | `/api/secrets` |
| Dominios | Dominio propio de la Instance |
| Bases de datos | `ManagedService` + binding |

**¿Construyes con Nixpacks?** El despliegue de esta guía construye con un Dockerfile. Añade uno al repositorio antes de migrar.

### 1.2 Crea el proyecto y el cliente

```bash
PROJECT_ID=$(curl -fsS -X POST "$AETHRA/api/projects" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"slug": "mi-proyecto", "name": "Mi proyecto"}' | jq -r .id)

CLIENT_ID=$(curl -fsS -X POST "$AETHRA/api/projects/$PROJECT_ID/clients" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"slug": "propio", "displayName": "Uso propio"}' | jq -r .id)
```

### 1.3 Crea el Template

Un Template por repositorio. La respuesta incluye el `webhookSecret`, que no se vuelve a mostrar; se usa en el paso 1.11.

```bash
TEMPLATE_JSON=$(curl -fsS -X POST "$AETHRA/api/projects/$PROJECT_ID/templates" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "slug": "tienda",
    "name": "Tienda",
    "gitRepoUrl": "https://github.com/mi-org/tienda.git",
    "branch": "main",
    "buildType": "Dockerfile"
  }')
TEMPLATE_ID=$(jq -r .id <<< "$TEMPLATE_JSON")
WEBHOOK_SECRET=$(jq -r .webhookSecret <<< "$TEMPLATE_JSON")
```

Si el repositorio es privado, guarda antes un token en `/settings/integrations/new` y añade su nombre como `accessTokenCredentialName`.

### 1.4 Define los servicios

Un Template tiene uno o más servicios y cada uno es un contenedor. Donde en Coolify tenías una Application por carpeta del monorepo, aquí pones un servicio por carpeta:

```bash
curl -fsS -X PUT "$AETHRA/api/templates/$TEMPLATE_ID/services" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "services": [
      {
        "name": "web", "image": "tienda-web", "port": 3000,
        "buildMode": "git", "dockerfilePath": "web/Dockerfile", "pathPrefixes": ["/"]
      },
      {
        "name": "api", "image": "tienda-api", "port": 8080,
        "buildMode": "git", "dockerfilePath": "api/Dockerfile", "pathPrefixes": ["/api"],
        "volumes": [{"name": "{instance}-uploads", "containerPath": "/app/uploads"}]
      }
    ]
  }'
```

- `buildMode: "git"` construye desde el repositorio; `"registry"` usa `image` tal cual.
- Sin `pathPrefixes` el servicio es interno: no recibe tráfico público.
- `{instance}` se sustituye por el slug de la Instance, para que dos instancias no compartan volumen.
- **Este `PUT` reemplaza la lista entera.** Envía siempre todos los servicios.

### 1.5 Crea la Instance

```bash
INSTANCE_ID=$(curl -fsS -X POST "$AETHRA/api/templates/$TEMPLATE_ID/instances" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "clientId": "'"$CLIENT_ID"'",
    "environment": "production",
    "targetVmId": "'"$VM_ID"'",
    "slugOverride": "tienda-propio-production",
    "autoDeployOnNewBuild": true
  }' | jq -r .id)
```

- **Usa un `slugOverride` único en la VM.** Los contenedores se llaman `{slug}-{servicio}`. El slug por defecto es `{client}-{entorno}` y se repite entre Templates; con el mismo slug, el despliegue de una Instance borra los contenedores de la otra.
- **No envíes `ports`.** Los puertos ya están en los servicios. Si los pones, Aethra crea una ruta hacia un contenedor que este despliegue no usa y el despliegue falla.

### 1.6 Carga variables y secretos

```bash
curl -fsS -X PUT "$AETHRA/api/env-vars?scopeType=instance&scopeId=$INSTANCE_ID" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "vars": [
      {"key": "NODE_ENV", "value": "production"},
      {"key": "PUBLIC_API_URL", "value": "https://tienda.miproyecto.com/api", "isBuildTime": true}
    ]
  }'

curl -fsS -X PUT "$AETHRA/api/secrets?scopeType=instance&scopeId=$INSTANCE_ID" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"secrets": [{"key": "SESSION_SECRET", "value": "cambia-este-valor"}]}'
```

Se pueden repetir: actualizan las claves que envías y dejan el resto. Los cambios llegan a los contenedores **en el siguiente despliegue**. Los secretos no se pasan al build.

### 1.7 Migra la base de datos

Sáltalo si el proyecto no usa ninguna. Crea el servicio en la **misma VM** que la aplicación:

```bash
SERVICE_ID=$(curl -fsS -X POST "$AETHRA/api/services" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "templateId": "postgres-16",
    "slug": "postgres-main",
    "name": "Postgres principal",
    "targetVmId": "'"$VM_ID"'"
  }' | jq -r .id)

curl -fsS -X POST "$AETHRA/api/services/$SERVICE_ID/bindings" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "instanceId": "'"$INSTANCE_ID"'",
    "resourceName": "tienda",
    "permissions": "Owner"
  }'
```

El binding crea la base `tienda` y el usuario `tienda_user`, e inyecta en la Instance `DATABASE_URL`, `POSTGRES_HOST`, `POSTGRES_PORT`, `POSTGRES_DB`, `POSTGRES_USER` y `POSTGRES_PASSWORD`.

- **`DATABASE_URL` cambia de formato.** Coolify da `postgres://…`; para PostgreSQL, Aethra da `Host=…;Port=…;Database=…;`. Si tu aplicación espera una URL, constrúyela con las variables `POSTGRES_*`.
- Pon siempre `resourceName`, con letras, números y `_`. Por defecto se usa el slug de la Instance, que lleva guiones y PostgreSQL lo rechaza.
- Si ya definiste a mano alguna de esas variables, el binding la reemplaza.
- Este despliegue no ejecuta el `migrationsHook` del binding. Lanza las migraciones al arrancar la aplicación.

Copia los datos **con la aplicación de Coolify parada o en solo lectura**; lo que se escriba después de la copia se pierde. Averigua el nombre del contenedor de origen con `docker ps`. El de destino es el `containerName` de la respuesta de este comando:

```bash
curl -fsS "$AETHRA/api/services/$SERVICE_ID" -b aethra-cookies.txt
```

```bash
docker exec CONTENEDOR_COOLIFY pg_dump -U postgres --no-owner --no-acl NOMBRE_BD > tienda.sql
docker exec -i CONTENEDOR_AETHRA psql -v ON_ERROR_STOP=1 -U tienda_user -d tienda < tienda.sql
```

Restaurar como `tienda_user` deja las tablas a nombre de la aplicación. Para Redis (`redis-7`), RabbitMQ (`rabbitmq-3-mgmt`), MySQL, MariaDB o MongoDB el servicio y el binding son iguales; cambian las variables y la copia de datos.

### 1.8 Primer despliegue

El comando espera a que termine el build, así que puede tardar varios minutos:

```bash
curl -sS --max-time 1800 -X POST "$AETHRA/api/instances/$INSTANCE_ID/deploy-native" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{}'
```

La respuesta indica `healthy`, las rutas creadas y los avisos. Si falla, Aethra restaura la versión anterior cuando la hay. El motivo queda en el historial:

```bash
curl -fsS "$AETHRA/api/deployments/instances/$INSTANCE_ID" -b aethra-cookies.txt
```

El despliegue también crea un monitor para la raíz de cada dominio.

### 1.9 Prueba sin tocar el dominio real

Coolify sigue sirviendo a tus usuarios. Pide la aplicación al proxy de Aethra por su hostname automático:

```bash
curl -fsS -H 'Host: tienda-propio-production.apps.miproyecto.com' "$AETHRA/"
```

> **No uses `/health` para comprobar tu aplicación.** En `/health` y `/health/ready` responde la propia Aethra en cualquier dominio, así que verías verde con la aplicación caída. Comprueba otra ruta.

### 1.10 Pasa el dominio

Asigna el dominio a la Instance:

```bash
curl -fsS -X POST "$AETHRA/api/instances/$INSTANCE_ID/custom-domain" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"customDomain": "tienda.miproyecto.com"}'
```

En unos segundos el dominio reemplaza al hostname automático como dirección de la aplicación. El registro DNS que ya tenías no se modifica, de modo que el tráfico sigue en Coolify. Comprueba que Aethra ya sabe servirlo:

```bash
curl -fsS -H 'Host: tienda.miproyecto.com' "$AETHRA/"
```

Cuando responda bien, busca el registro y apunta su contenido a Aethra. **Este es el paso que mueve el tráfico:**

```bash
RECORD_ID=$(curl -fsS "$AETHRA/api/cloudflare/zones/$ZONE_ID/records" \
  -b aethra-cookies.txt \
  | jq -r '.[] | select(.name == "tienda.miproyecto.com") | .id')

curl -fsS -X PATCH "$AETHRA/api/cloudflare/records/$RECORD_ID" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{"content": "203.0.113.10"}'
```

Anota el contenido anterior: es lo que necesitas para volver atrás. `PATCH` no cambia el tipo del registro. Si pasas de una IP (`A`) a un túnel (`CNAME`), hazlo en el panel de Cloudflare.

### 1.11 Cambia el webhook

En GitHub, abre *Settings → Webhooks* del repositorio:

1. Borra el webhook de Coolify, o cada push desplegará en los dos sitios.
2. Crea otro con la URL `https://TU-AETHRA/webhooks/git`, tipo `application/json`, el valor de `$WEBHOOK_SECRET` y solo el evento *push*.

Un push a la rama del Template despliega sus instancias. Si el Template tiene `watchPaths`, solo cuando el push toca esas rutas.

### 1.12 Monitor y notas

Añade un monitor si quieres vigilar algo más que la raíz:

```bash
curl -fsS -X POST "$AETHRA/api/monitors" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "slug": "tienda-status",
    "name": "Tienda: estado",
    "url": "https://tienda.miproyecto.com/status",
    "expectedStatusCodes": [200],
    "intervalSec": 60,
    "instanceId": "'"$INSTANCE_ID"'"
  }'
```

Las notas van con el proyecto, y las contraseñas sueltas, como dato fijado y cifrado:

```bash
curl -fsS -X POST "$AETHRA/api/notes" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "scopeType": "Project",
    "scopeId": "'"$PROJECT_ID"'",
    "title": "Migración desde Coolify",
    "markdownBody": "Contenido anterior del DNS y fecha del cambio."
  }'

curl -fsS -X PUT "$AETHRA/api/pinned-facts" \
  -b aethra-cookies.txt -H 'Content-Type: application/json' \
  -d '{
    "scopeType": "Project",
    "scopeId": "'"$PROJECT_ID"'",
    "key": "backoffice_password",
    "value": "cambia-este-valor",
    "isSecret": true
  }'
```

## 2. Volver atrás

1. Repite el `PATCH` del paso 1.10 con el contenido anterior del registro.
2. Arranca de nuevo la aplicación en Coolify.
3. Si la aplicación escribió datos nuevos en la base de Aethra, cópialos de vuelta. El cambio de DNS no los mueve.

Por eso conviene **parar** la aplicación en Coolify, no borrarla, hasta llevar unos días estable.

## 3. Apagar lo anterior

Cuando no quede ningún proyecto en Coolify:

1. Haz copia de seguridad de sus volúmenes y comprueba que se puede leer.
2. Para Coolify, su proxy, Uptime Kuma y los agentes de Beszel. Espera unos días antes de borrar nada.
3. Borra `aethra-cookies.txt` si aún existe.

## 4. Lista por proyecto

```text
[ ] 1.1   Inventario hecho
[ ] 1.2   Proyecto y cliente creados
[ ] 1.3   Template creado y webhookSecret guardado
[ ] 1.4   Servicios definidos
[ ] 1.5   Instance creada, con slugOverride único
[ ] 1.6   Variables y secretos cargados
[ ] 1.7   Base de datos creada y datos copiados
[ ] 1.8   Primer despliegue con healthy = true
[ ] 1.9   Probada por el hostname automático
[ ] 1.10  Dominio asignado y DNS cambiado (contenido anterior anotado)
[ ] 1.11  Webhook de Coolify borrado y el de Aethra creado
[ ] 1.12  Monitor y notas
```

## 5. Referencias

- **REST:** `/openapi/v1.json` de tu instancia, con sesión de administrador.
- **MCP:** las mismas operaciones están disponibles como tools en `/mcp`; `tools/list` las enumera.
