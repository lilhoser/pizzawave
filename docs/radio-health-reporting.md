# Radio health reporting

The optional radio health publisher reads its protected application settings
from the file selected by `PIZZAD_RADIO_HEALTH_REPORTING_CONFIG`. Set
`TopicPrefix` and `ClientId` to the identifiers assigned for the deployment.
The publisher writes the summary and availability under that topic prefix.

Set `PIZZAD_PUBLIC_ORIGIN` to the application origin used by external
dashboard links. Without an origin, links use paths relative to PizzaWave.
Keep actual broker and receiver addresses and credential paths in the
deployment configuration.
