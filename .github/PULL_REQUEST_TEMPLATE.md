# Pull request checklist

Copy this into the PR description and tick each item.

## Protocol

- [ ] `protocol/schema/pyrolinkvr.fbs` changes are accompanied by regenerated
      C++ and C# bindings committed in the same PR.
- [ ] A schema change bumps `proto_version` when the wire format is not
      backward compatible.
- [ ] `dotnet test protocol/csharp/PyrolinkVR.Protocol.Tests` passes, including
      the cross-language tests (build the C++ harness first:
      `scripts/build-conformance.ps1`).
- [ ] New sample fields added to one language's conformance sample are added to
      the other language's sample too, with identical values.

## Codec

- [ ] Encoder changes keep the bitstream deterministic; golden vectors under
      `codec/conformance` are unchanged or deliberately regenerated with a
      documented format bump.
- [ ] No temporal dependency was added to the codec's intra path that raises
      decode latency (preserve <=45 ms p50 motion-to-photon targets).

## General

- [ ] No secrets, machine paths, or personal data committed.