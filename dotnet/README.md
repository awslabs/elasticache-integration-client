# ElastiCache Integrations .NET foundation

This directory contains the `net8.0` project scaffold, AWS SDK for .NET
DynamoDB interception seam, and the RESP codec used by the cache client.

`Install` and `Attach` take the AWS SDK's `ClientConfig` base type. DynamoDB is
the service covered by this foundation's tests. `CreateDynamoDBClient` provides
a DynamoDB client that owns its integration handle.

The interceptor seam is asynchronous because the `net8.0` DynamoDB service
APIs are asynchronous. A direct synchronous HTTP transport call bypasses the
interceptor and preserves the SDK's normal origin path.

Run the local checks from this directory:

```sh
dotnet restore
dotnet format --verify-no-changes
dotnet build -warnaserror
dotnet test
```
