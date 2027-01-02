# Telemetry

Adjutant writes logs. It has no traces, metrics or usage reporting.

## Log files

| Server | File in the `logs` folder of the [data directory](configuration.md#configuration-location) | Console |
|---|---|---|
| HTTP (`Adjutant.HttpServer`) | `adjutant-http-<date>.log` | Yes |
| Stdio (`Adjutant.StdioServer`) | `adjutant-<date>.log` | No, standard output carries the MCP protocol |

A new file starts each day, and files older than seven days are deleted. The level is Information, and
Warning for `Microsoft.*`. Neither can be configured.

## OpenTelemetry

The stdio server can send its log to an OpenTelemetry collector (OTLP) instead of the file. Setting
`OTEL_EXPORTER_OTLP_ENDPOINT` turns this on.

Known limits:

- The exporter takes its own settings from the server's configuration, which contains only environment
  variables with the `ADJUTANT_` prefix. To send to another address than `http://localhost:4317`, set the
  endpoint twice:

  ```bash
  export OTEL_EXPORTER_OTLP_ENDPOINT=http://collector:4317
  export ADJUTANT_OTEL_EXPORTER_OTLP_ENDPOINT=http://collector:4317
  ```

- The HTTP server reads the variable too, but its log goes only to the console and the file.
