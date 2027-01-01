# fiapx-video-api

API do ciclo de vida dos vídeos da plataforma **FIAP X** (.NET 10). É a dona do agregado Vídeo e do seu status:
cria o vídeo, gera as URLs pré-assinadas de upload e download no S3, publica `video.uploaded` e consome os eventos do
`video-processor` para atualizar o status que o usuário lista.

> Parte da plataforma FIAP X: arquitetura, ADRs e contratos ficam em [`FiapXHacka/fiapx`](https://github.com/FiapXHacka/fiapx).

[![Quality Gate](https://sonarcloud.io/api/project_badges/measure?project=FiapXHacka_fiapx-video-api&metric=alert_status)](https://sonarcloud.io/summary/new_code?id=FiapXHacka_fiapx-video-api)
[![Coverage](https://sonarcloud.io/api/project_badges/measure?project=FiapXHacka_fiapx-video-api&metric=coverage)](https://sonarcloud.io/summary/new_code?id=FiapXHacka_fiapx-video-api)

## Platform overview

```
cliente ── JWT ──▶ API Gateway ──▶ video-api (este repo) ──▶ PostgreSQL video_db
                                     │  outbox ──▶ RabbitMQ fiapx.events ── video.uploaded ──▶ video-processor
                                     └◀── video-api.video-status ◀── processing-started | processed | processing-failed
```

## Estado atual

| Pronto | Próximas issues |
|---|---|
| Clean Architecture (Domain, Application, Infrastructure, Api) | |
| EF Core 10 + Npgsql, migration inicial = [`db/schema.sql`](db/schema.sql) | |
| Outbox transacional + relay com publisher confirms | |
| Consumer com ack manual, inbox e DLQ | #9 manifests Kubernetes e deploy |
| Validação de JWT RS256 do identity-service | |
| `/health/live`, `/health/ready`, OpenTelemetry (OTLP), logs JSON | |
| #2 máquina de estados do Vídeo | |
| #3 `POST /videos` com URL pré-assinada e rate limit | |
| #4 `POST /videos/{id}/upload-complete` + `video.uploaded` (outbox) | |
| #7 `GET /videos/{id}/download` (URL pré-assinada) | |
| #6 `GET /videos` (cache Redis) e `GET /videos/{id}` | |
| #8 job de reconciliação e limpeza de outbox/inbox | |
| #5 status a partir dos eventos do worker | |

## Estrutura

```
src/FiapX.VideoApi.Domain           agregado Video (por enquanto só a criação)
src/FiapX.VideoApi.Application      portas: IOutbox, IIntegrationEventConsumer<T>, contratos dos eventos
src/FiapX.VideoApi.Infrastructure   Persistence/ (EF Core, migrations)  Messaging/ (CloudEvents, outbox, RabbitMQ)
src/FiapX.VideoApi.Api              Program, autenticação, health checks, telemetria
tests/FiapX.VideoApi.UnitTests
tests/FiapX.VideoApi.IntegrationTests   Testcontainers: PostgreSQL 17 + RabbitMQ 4
```

### Mensageria (ADR-0006 e ADR-0007)

- **Publicar:** o caso de uso chama `IOutbox.Enqueue(type, subject, data)` e salva o `DbContext`. O evento é gravado
  em `outbox_messages` na mesma transação. O `OutboxRelay` publica em `fiapx.events` com *publisher confirms* e
  `mandatory`: sem fila vinculada, a mensagem continua na outbox, em vez de ser descartada.
- **Consumir:** `services.AddIntegrationEventConsumer<VideoProcessedData, Consumer>("video.processed")`. A fila
  `video-api.video-status`, a DLQ e os bindings são declarados ao subir. O `BasicConsume` só acontece se houver
  pelo menos um consumer registrado; sem consumer, as mensagens esperam na fila durável. Se o mesmo tipo for registrado
  duas vezes, vale o último (é assim que os testes trocam um consumer da aplicação).

| Situação | Ação |
|---|---|
| Consumer executou (efeito e inbox gravados) | `BasicAck` |
| Mensagem já presente na inbox (duplicada) | `BasicAck`. A linha da inbox é reservada com `INSERT … ON CONFLICT DO NOTHING` **antes** do consumer rodar, então cópias processadas em paralelo esperam umas pelas outras e o consumer executa uma única vez |
| `type` que não está ligado à fila, ou envelope sem `id`/`type` | `BasicAck` + log de aviso |
| `type` ligado à fila, mas ainda sem consumer | `BasicReject(requeue: false)` → DLQ, para não perder o evento |
| `type` conhecido com `data` inválido | `BasicReject(requeue: false)` → DLQ, sem novas tentativas |
| Consumer lançou exceção | até `RabbitMq:MaxHandlerAttempts` (3) tentativas no processo, com backoff exponencial e jitter a partir de `RabbitMq:HandlerRetryDelay` (200 ms), cada uma em escopo e transação novos; depois `BasicReject(requeue: false)` → DLQ |
| Desligamento durante o processamento | `BasicNack(requeue: true)`; gasta uma entrega do `x-delivery-limit` |
| Processo cai no meio da mensagem | o broker reentrega, a contagem sobe e o `x-delivery-limit` manda para a DLQ |

`BasicNack(requeue: true)` nunca é usado para falha: a reentrega é imediata, sem backoff (ADR-0007). O consumer processa `RabbitMq:ConsumerConcurrency` (4) mensagens em
paralelo, com `RabbitMq:PrefetchCount` (16).

## Configuração

Chaves canônicas, iguais nos três serviços .NET. Credenciais só por variável de ambiente, nunca nos `appsettings`.

| Variável | Padrão / exemplo | Descrição |
|---|---|---|
| `ConnectionStrings__Postgres` | `Host=postgres;Database=video_db;Username=video_svc;Password=…` | Banco `video_db` |
| `RabbitMq__Uri` | `amqp://video_svc:…@rabbitmq:5672/` | Broker |
| `RabbitMq__ClientName` | `video-api` | Nome da conexão e `source` dos eventos (`fiapx/video-api`) |
| `RabbitMq__Exchange` / `RabbitMq__DeadLetterExchange` | `fiapx.events` / `fiapx.dlx` | |
| `RabbitMq__PrefetchCount` / `RabbitMq__ConsumerConcurrency` | `16` / `4` | |
| `RabbitMq__MaxHandlerAttempts` / `RabbitMq__HandlerRetryDelay` | `3` / `00:00:00.200` | Retry no processo |
| `Outbox__Enabled` / `PollInterval` / `BatchSize` / `MaxBackoff` | `true` / `00:00:01` / `50` / `00:00:30` | Relay da outbox |
| `Auth__Issuer` | `http://localhost:8080` | `iss` público (o gateway) |
| `Auth__Audience` | `fiapx-api` | |
| `Auth__MetadataAddress` | `http://identity-service:8080/.well-known/openid-configuration` | Descoberta OIDC acessível pelo serviço |
| `Auth__RequireHttpsMetadata` | `true` (`false` só localmente) | |
| `Database__MigrateOnStartup` | `false` (`true` no docker-compose) | Aplicar migrations ao subir |
| `ConnectionStrings__Redis` | `redis:6379` | Rate limit; vazio = sem limite (falha aberto) |
| `S3__Bucket` | `fiapx-videos-local` | Obrigatório |
| `S3__ServiceUrl` | `http://s3:9000` (vazio na AWS) | Endpoint que a API usa |
| `S3__PublicServiceUrl` | `http://localhost:9000` (vazio na AWS) | Endpoint escrito nas URLs pré-assinadas, aberto pelo cliente |
| `S3__ForcePathStyle` / `S3__Region` | `true` no compose / `us-east-1` | |
| `S3__AccessKey` / `S3__SecretKey` | só local | Na AWS, a cadeia padrão de credenciais (IRSA) |
| `Uploads__MaxSizeBytes` / `Uploads__UrlLifetime` | `524288000` / `00:15:00` | ADR-0018 / ADR-0008 |
| `Uploads__FramesPerSecond` | `1` | `options.fps` do `video.uploaded` |
| `Downloads__UrlLifetime` | `00:05:00` | Validade da URL de download (ADR-0008) |
| `Cache__VideoListTtl` | `00:00:30` | TTL das páginas da listagem (ADR-0010) |
| `RateLimiting__CreateVideo__PermitLimit` / `Window` | `30` / `00:01:00` | ADR-0010 |
| `Reconciliation__Interval` | `00:05:00` | Intervalo do job de reconciliação (#8) |
| `Reconciliation__PendingUploadTimeout` / `UploadedTimeout` / `ProcessingTimeout` | `01:00:00` / `06:00:00` / `00:45:00` | Orçamento de tempo do ADR-0007 |
| `Reconciliation__MessageRetention` / `BatchSize` | `7.00:00:00` / `100` | Retenção de outbox/inbox; vídeos por transação |
| `OTEL_EXPORTER_OTLP_ENDPOINT` / `OTEL_SERVICE_NAME` | `http://otel-lgtm:4317` / `video-api` | Sem endpoint, nada é exportado |

`GET /me` devolve `sub`, `email` e `name` do token: serve para conferir que um token do identity-service é aceito aqui.

### `POST /videos` (#3)

```http
POST /videos
Authorization: Bearer <token>
Content-Type: application/json

{ "fileName": "aula.mp4", "contentType": "video/mp4", "sizeBytes": 10485760 }
```

`201 Created` (`Location: /videos/{videoId}`) com `{ "videoId", "uploadUrl", "expiresAt" }`. O cliente envia os bytes
direto ao S3, sem passar pela API (ADR-0008):

```bash
curl -X PUT -H "Content-Type: video/mp4" --data-binary @aula.mp4 "$uploadUrl"
```

- Validação (`400` com `errors` por campo): extensão `.mp4`, `.avi`, `.mov` ou `.mkv`; `contentType` `video/*`;
  `sizeBytes` de 1 byte a 500 MB; nome com até 255 caracteres, sem barras.
- O vídeo é criado em `PENDING_UPLOAD` com a chave `uploads/{userId}/{videoId}/original.{ext}`: só ids, nada digitado
  pelo usuário vira caminho.
- A URL (SigV4, 15 min) assina `Content-Type` e `Content-Length`: um upload de outro tipo ou tamanho recebe `403` do S3
  (testado contra o RustFS). O tamanho real ainda é conferido com `HEAD` na confirmação (#4).
- No compose, a URL usa `S3__PublicServiceUrl` (`localhost:9000`), porque `s3:9000` só resolve dentro da rede.
- **Rate limit** (ADR-0010): 30 criações por minuto por usuário, janela fixa no Redis compartilhada entre as réplicas.
  Acima disso, `429` com `Retry-After` até o fim da janela. Com o Redis fora do ar a requisição passa (falha aberto) e
  conta em `fiapx.rate_limit.fail_open`; recusas contam em `fiapx.rate_limit.rejected`.

### `POST /videos/{id}/upload-complete` (#4)

Depois do `PUT`, o cliente confirma. A API faz `HEAD` no objeto (pelo endpoint interno `S3__ServiceUrl`) e, numa única
transação, passa o vídeo para `UPLOADED` e grava `video.uploaded` na outbox. O relay publica com publisher confirms, então
**o broker fora do ar não impede a confirmação**: o evento espera na outbox (testado).

| Situação | Resposta |
|---|---|
| Objeto no bucket com o tamanho declarado | `202 Accepted` `{ videoId, status: "UPLOADED" }` |
| Já confirmado (ou já em processamento/concluído) | `202` com o status atual, sem novo evento |
| Confirmações simultâneas | todas `202`, um único `video.uploaded` (token de concorrência do vídeo) |
| Objeto inexistente (o `PUT` não terminou) | `409`; pode confirmar de novo depois do upload |
| Objeto com outro tamanho ou acima do limite | `409` |
| Upload expirado | `409`; é preciso criar o vídeo de novo |
| Vídeo de outro usuário ou inexistente | `404` (não revela se o id existe) |

O payload do `video.uploaded` é validado contra uma cópia do `asyncapi.yaml` do repo `fiapx`
(`tests/FiapX.VideoApi.UnitTests/Contracts`), com os testes negativos que provam que o validador recusa um payload
inválido. O CI falha se a cópia divergir do `fiapx`.

A confirmação invalida o cache da listagem do usuário (ver #6 abaixo).

### `GET /videos/{id}/download` (#7)

O zip não passa pela API (ADR-0008): ela responde `302` para uma URL pré-assinada de `GET` (5 min, `Cache-Control:
no-store`), e o cliente baixa direto do S3. A URL leva `response-content-disposition`, então o navegador salva
`frames-{nome do vídeo}.zip` (com `filename*` UTF-8 para acentos) em vez de um `frames.zip` genérico.

| Situação | Resposta |
|---|---|
| `COMPLETED` | `302 Location: <URL pré-assinada>` |
| Outro status | `409` com `status` atual (ex.: `PROCESSING`) |
| Vídeo de outro usuário ou inexistente | `404` |

```bash
curl -L -OJ -H "Authorization: Bearer $TOKEN" http://localhost:8080/videos/$VIDEO_ID/download
```

O `-L` segue o redirect sem reenviar o token para outro host; a assinatura da URL é a autorização.

`GET /videos/{id}/download-url` devolve a mesma URL em JSON, com os mesmos erros:

```json
{ "url": "https://...", "expiresAt": "2026-12-29T15:05:00+00:00" }
```

É para o front em outra origem (GitHub Pages): ao seguir o `302` com `fetch`, o navegador manda `Origin: null`, e o CORS
restrito do bucket recusa.

### `GET /videos` e `GET /videos/{id}` (#6)

`GET /videos?page=1&pageSize=20&status=PROCESSING` devolve `{ items, page, pageSize, total }`, do mais novo para o mais
antigo. Cada item traz `id, fileName, status, frameCount, errorCode, errorMessage, createdAt, completedAt`. `pageSize` vai
de 1 a 50, e `status` é opcional. `GET /videos/{id}` traz o detalhe, com `downloadUrl` quando `COMPLETED`.

- **Isolamento:** toda consulta filtra `user_id = sub`; o vídeo de outro usuário é `404`.
- **Cache-aside no Redis** (ADR-0010, TTL 30 s), por página, tamanho e filtro.
- **Geração por usuário em vez de apagar chaves.** A chave `videos:user:{userId}:gen` faz parte de toda chave de página, e
  invalidar é incrementá-la; as páginas antigas não são mais lidas e expiram pelo TTL. Isso dispensa o `SCAN`/conjunto de
  índice e não tem a corrida do "apagar": uma leitura do banco feita antes do commit grava a página na geração antiga.
- **Invalidação depois do commit, para qualquer escrita:** um interceptor do EF Core coleta os usuários dos vídeos
  inseridos ou alterados e invalida logo depois do `SaveChanges`, ou no commit quando há transação explícita (os
  consumers de eventos rodam numa, com a inbox). Rollback descarta. Criar, confirmar, os consumers de eventos (#5) e o
  reconciliador (#8) invalidam sem precisar saber do cache.
- **Redis fora do ar:** a listagem vem do Postgres (testado). Métrica `fiapx.cache.requests{cache, result=hit|miss|error}`.

### Status a partir dos eventos do worker (#5)

A video-api é a dona do status: o worker só emite eventos, e `VideoProcessingEvents` aplica cada um no vídeo.

| Evento | Transição | Grava |
|---|---|---|
| `video.processing-started` | `UPLOADED` → `PROCESSING` (ou renova o início de uma nova tentativa) | `processingStartedAt` |
| `video.processed` | `UPLOADED`/`PROCESSING` → `COMPLETED`, ou `FAILED` por `PROCESSING_TIMEOUT` → `COMPLETED` | `frameCount`, `resultKey`, `resultSizeBytes` |
| `video.processing-failed` | `UPLOADED`/`PROCESSING` → `FAILED` | `errorCode`, `errorMessage` |

- **Duplicado:** a inbox (id do CloudEvent) barra antes do consumer rodar.
- **Fora de ordem:** a máquina de estados só aceita transições para frente. Um `processing-started` atrasado, uma falha
  de tentativa antiga depois do `COMPLETED` ou o próprio `processing-failed` do reconciliador voltando pela fila são
  registrados no log e não mudam nada.
- **Concorrência:** a linha do vídeo é lida com `FOR UPDATE` na transação da inbox, então dois eventos do mesmo vídeo
  (ou o reconciliador, que usa `SKIP LOCKED`) não se atropelam.
- **Validação:** o `resultKey` precisa estar em `results/{userId}/{videoId}/`, porque é ele que o download assina. Fora
  disso, o consumer lança, a mensagem é retentada e vai para a DLQ. Vídeo inexistente ou de outro usuário: log e ack.
- O cache da listagem é invalidado depois do commit pelo interceptor, como nas outras escritas.

### Reconciliação (#8)

Rede de segurança do fluxo 3.7: nenhum vídeo aceito fica aberto para sempre. Um `BackgroundService` roda no start e depois
a cada 5 min:

| Situação | Prazo (ADR-0007) | Resultado |
|---|---|---|
| `PENDING_UPLOAD` | 1 h desde a criação | `EXPIRED` (sem evento: o upload nunca foi confirmado) |
| `UPLOADED` (na fila) | 6 h desde a confirmação | `FAILED` (`PROCESSING_TIMEOUT`) + `video.processing-failed` na outbox |
| `PROCESSING` | 45 min desde o **último** `video.processing-started` | idem |

- **Prazos do ADR, não os 30 min da issue.** O `PROCESSING` precisa durar mais que o `x-consumer-timeout` de 40 min da fila
  do worker, senão o reconciliador desiste de um vídeo que ainda está no prazo. E 6 h de fila num pico não é falha. A
  configuração recusa subir se os prazos não respeitarem essa ordem.
- **Várias réplicas:** cada lote trava suas linhas com `FOR UPDATE SKIP LOCKED`; duas réplicas nunca fecham o mesmo vídeo
  (testado com 4 em paralelo), e um vídeo que um consumer está atualizando fica para a próxima rodada.
- **Status e evento na mesma transação** (outbox). Se o `video.processed` chegar depois do timeout, o vídeo ainda vira
  `COMPLETED` (máquina de estados do #2). O cache da listagem é invalidado pelo interceptor, como nas outras escritas.
- **Limpeza:** linhas da outbox **publicadas** e da inbox com mais de 7 dias são apagadas. Um evento pendente nunca é
  apagado, por mais velho que seja.
- **Métricas:** `fiapx.reconciler.videos{status=EXPIRED|FAILED}` e `fiapx.reconciler.messages_deleted{table}`.

## Desenvolvimento

Requisitos: SDK .NET 10 e Docker (os testes de integração sobem Postgres e RabbitMQ com Testcontainers).

```bash
dotnet build FiapX.VideoApi.slnx
dotnet test FiapX.VideoApi.slnx
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/FiapX.VideoApi.Api   # http://localhost:8082
```

Para subir junto com o resto da plataforma, use o `docker-compose.yml` do repositório [`fiapx`](https://github.com/FiapXHacka/fiapx).

### Schema do banco

As migrations do EF Core são a fonte da verdade (ADR-0009). O `db/schema.sql`, entregável do hackathon, é a saída
idempotente delas, e o CI falha se o modelo tiver mudanças sem migration ou se o script estiver desatualizado:

```bash
dotnet tool restore     # dotnet-ef 10.0.15, fixado em .config/dotnet-tools.json
dotnet ef migrations add <Nome> -p src/FiapX.VideoApi.Infrastructure -s src/FiapX.VideoApi.Infrastructure -o Persistence/Migrations
dotnet ef migrations script --idempotent -p src/FiapX.VideoApi.Infrastructure -s src/FiapX.VideoApi.Infrastructure -o db/schema.sql
```

Com `Database__MigrateOnStartup=true`, várias réplicas podem subir juntas porque `MigrationLock` envolve a migração
inteira num `pg_advisory_lock` de sessão. O lock nativo **não basta**: o Npgsql trava a `__EFMigrationsHistory` dentro da
transação, e o EF Core 10 faz commit a cada migration. O lock é solto entre uma migration e outra, enquanto a lista de
pendentes foi lida uma vez só. Com duas migrations pendentes, outra réplica aplica a segunda nesse intervalo, e esta falha
ao aplicá-la de novo ("column already exists"). Um teste de integração roda 4 migrações simultâneas num banco vazio.

### Testes de mutação

O Stryker.NET altera o código do domínio (troca `==` por `!=`, remove `return`, etc.) e confere se algum teste unitário
falha. A configuração fica em `tests/FiapX.VideoApi.UnitTests/stryker-config.json`; o CI reprova abaixo de 85%.

```bash
dotnet tool restore
cd tests/FiapX.VideoApi.UnitTests && dotnet stryker   # relatório em StrykerOutput/<data>/reports/mutation-report.html
```

## CI

`.github/workflows/ci.yml`: build → checagem das migrations e do `db/schema.sql` → testes (unitários e integração) com cobertura → SonarQube Cloud (análise *secretless*
via OIDC) → build da imagem. Em paralelo, o job `mutation` roda o Stryker no domínio e publica o relatório HTML como
artefato. `commit-lint.yml` exige Conventional Commits em inglês, sem `Co-authored-by`.
