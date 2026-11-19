## Summary
Briefly describe the changes in this pull request.

## Checklist
- [ ] `dotnet build Glacier.Remote.slnx -c Release` succeeds with 0 errors
- [ ] `dotnet test Glacier.Remote.slnx -c Release` passes all tests
- [ ] Hot paths preserve zero-allocation `Span<T>` / `ArrayPool<byte>` discipline
- [ ] No secrets, certificates, or build artifacts are included
