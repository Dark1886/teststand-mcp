# Copilot SDK host

Starts the server through the GitHub Copilot SDK, lists its tools and measures which tool the model picks.

```powershell
dotnet run --project Test/CopilotHost -- list
dotnet run --project Test/CopilotHost -- bench --model <model id> --search on  --out on.json
dotnet run --project Test/CopilotHost -- bench --model <model id> --search off --out off.json
dotnet run --project Test/CopilotHost -- bench --model <model id> --gateway   --out gateway.json
```

- `list` needs no sign-in. `bench` needs a signed-in GitHub Copilot account and uses its quota: 40 requests a run.
- Without `--server`, both use a stub that lists the saved 1.9.7 catalog and answers every call with success.
  This measures tool choice only, so it needs no TestStand.
- `--gateway` puts the gateway in front of the stub, so `bench --gateway` compares with the runs above.
- `--server <path to TestStandMCP.exe>` uses the real server. `bench` approves every call, so it then changes
  files and runs sequences. Use it only on a test station.
- `requests.json` holds the requests; a request counts as picked when any tool in `expectAny` was called.
