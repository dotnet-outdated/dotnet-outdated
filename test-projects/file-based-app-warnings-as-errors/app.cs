#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property WarningsAsErrors=NU1603
#:package DotNetOutdated.Fake.Json@11.0.0

// There is no 11.0.0, so restore uses 11.0.1 and warns with NU1603.
Console.WriteLine("Hello from an app that treats a restore warning as an error");
