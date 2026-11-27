# XenAPI

The device-clustering pipeline as an always-on web API. Same `Logic.dll` + `Model.dll` as the console
apps, but no console and no prompts: it runs as a Windows service on SSSBPD01 and answers HTTP requests
24 hours a day. It calls the ML service (same server, port 8000) for predictions and SQL Server
(Neptune, `XenCreator`) for data.

## Endpoints

| Method | Path | What it does |
|--------|------|--------------|
| GET | `/api/health` | ML service, models and SQL status. Needs no key. |
| GET | `/api/projects` | Projects available in the source table (the console app's option 1 list). |
| POST | `/api/predict/project/{projectCode}` | Run a project that is already in SQL. |
| POST | `/api/predict/devices` | Run devices sent as a JSON body. |
| POST | `/api/predict/upload` | Run devices sent as an uploaded `.json` file (multipart field `file`). |

The last two take the same JSON:

```json
{ "project_code": "A1825", "customer_code": "UGS", "data_ids": ["CR1201", "CR1202", "PU1201"] }
```

The customer must already have a quota pattern in `dbo.PatternCluster`, otherwise the call returns
**422** before any prediction is made. Results are saved to `dbo.OutputDeviceAssignment` and
`dbo.DeviceReviewQueue` under the given project code, exactly as for a project read from SQL.

Status codes: `400` bad or missing JSON, `401` wrong/missing `X-Api-Key`, `404` project not in SQL,
`422` no quota pattern for the customer, `502` ML service unreachable, `500` anything else (details in the log).

```powershell
curl http://<server>:5080/api/health
curl -X POST http://<server>:5080/api/predict/upload -F "file=@A1825.json"
```

## Configuration

Environment variable, or the same setting in `appsettings.json`:

| Variable | Default | |
|----------|---------|--|
| `SQL_CONN` | — | **Required.** Set machine-wide on the server; never commit it. |
| `ML_SERVICE_URL` | `http://127.0.0.1:8000` | |
| `XENAPI_KEY` | *(none)* | If set, `/api` calls need header `X-Api-Key`. |
| `SQL_SOURCE_TABLE`, `SQL_QUOTA_TABLE`, `SQL_REVIEW_QUEUE_TABLE`, `SQL_ASSIGNMENT_TABLE` | as the console apps | |
| `Urls` / `ASPNETCORE_URLS` | `http://0.0.0.0:5080` | |

## Deploy

On the dev PC:

```powershell
.\Prediction_service\XenAPI\deploy\publish-xenapi.ps1 -Destination \\SSSBPD01\<share>\XenAPI
```

On SSSBPD01, PowerShell as Administrator, in the copied folder (set `SQL_CONN` first — see the top of the script):

```powershell
.\install-xenapi.ps1            # first time
.\install-xenapi.ps1 -Update    # later releases
```

The service starts at boot and restarts itself after a crash (5 s, 15 s, then 60 s).

## Not done yet

- **HTTPS.** The diagram shows the browser calling over HTTPS; this serves plain HTTP until a certificate is bound.
- **The UI.** The browser front end in the diagram is a separate piece; this is the API it will call.
