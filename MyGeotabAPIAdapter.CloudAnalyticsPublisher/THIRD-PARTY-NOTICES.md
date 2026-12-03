# Third-Party Notices

The Cloud Analytics Publisher, part of the MyGeotab API Adapter solution, includes the third-party software listed
below: the libraries it references directly and the ones they bring with them, and the native libraries built into
ParquetSharp's native library (see "Libraries inside ParquetSharpNative" below).

Each package is self-contained, so it also carries the .NET runtime. The .NET runtime is Microsoft's and is covered by
its own licence, the MIT License (the .NET Foundation text under "MIT License" below), with Microsoft's own
third-party notices for it; its files are not listed here. Geotab's own MyGeotab
SDK (`Geotab.Checkmate.ObjectModel`: `Geotab.Certificates.dll`, `Geotab.Checkmate.MachineSettings.dll`, `Geotab.Checkmate.ObjectModel.dll`, `Geotab.Collections.dll`, `Geotab.MachineSettings.dll`, `Geotab.Rand.Utility.dll`, `Geotab.Reflection.dll`, `Geotab.Tasks.dll`, `Geotab.Utils.dll`, `Geotab.XmlSerializer.dll`) is not third-party
software and is not listed. Each library is distributed under its own licence, named here as its NuGet package
declares it, and each licence's text follows in full.

| Package | Files | Authors | Licence |
|---|---|---|---|
| [Apache.Arrow](https://arrow.apache.org/) | `Apache.Arrow.dll` | The Apache Software Foundation | Apache-2.0 |
| [AWSSDK.Core](https://github.com/aws/aws-sdk-net/) | `AWSSDK.Core.dll` | Amazon Web Services | Apache-2.0 |
| [AWSSDK.Extensions.Numerics](https://github.com/aws/aws-sdk-net/) | `AWSSDK.Extensions.Numerics.dll` | Amazon Web Services | Apache-2.0 |
| [AWSSDK.S3](https://github.com/aws/aws-sdk-net/) | `AWSSDK.S3.dll` | Amazon Web Services | Apache-2.0 |
| [AWSSDK.SecurityToken](https://github.com/aws/aws-sdk-net/) | `AWSSDK.SecurityToken.dll` | Amazon Web Services | Apache-2.0 |
| [Azure.Core](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Core_1.60.0/sdk/core/Azure.Core/README.md) | `Azure.Core.dll` | Microsoft | MIT |
| [Azure.Identity](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Identity_1.21.0/sdk/identity/Azure.Identity/README.md) | `Azure.Identity.dll` | Microsoft | MIT |
| [Azure.Storage.Blobs](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Storage.Blobs_12.30.2/sdk/storage/Azure.Storage.Blobs/README.md) | `Azure.Storage.Blobs.dll` | Microsoft | MIT |
| [Azure.Storage.Common](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Storage.Common_12.29.1/sdk/storage/Azure.Storage.Common/README.md) | `Azure.Storage.Common.dll` | Microsoft | MIT |
| [Azure.Storage.Files.DataLake](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Storage.Files.DataLake_12.28.1/sdk/storage/Azure.Storage.Files.DataLake/README.md) | `Azure.Storage.Files.DataLake.dll` | Microsoft | MIT |
| [Dapper](https://github.com/DapperLib/Dapper) | `Dapper.dll` | Sam Saffron,Marc Gravell,Nick Craver | Apache-2.0 |
| [FastMember](https://github.com/mgravell/fast-member) | `FastMember.dll` | Marc Gravell | Apache-2.0 |
| [Microsoft.Bcl.AsyncInterfaces](https://dot.net/) | `Microsoft.Bcl.AsyncInterfaces.dll` | Microsoft | MIT |
| [Microsoft.Bcl.Cryptography](https://dot.net/) | `Microsoft.Bcl.Cryptography.dll` | Microsoft | MIT |
| [Microsoft.Data.SqlClient.Extensions.Abstractions](https://aka.ms/sqlclientproject) | `Microsoft.Data.SqlClient.Extensions.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Data.SqlClient.Internal.Logging](https://aka.ms/sqlclientproject) | `Microsoft.Data.SqlClient.Internal.Logging.dll` | Microsoft | MIT |
| [Microsoft.Data.SqlClient.SNI.runtime](https://aka.ms/sqlclientproject) | `Microsoft.Data.SqlClient.SNI.dll` | Microsoft | Microsoft Software License Terms |
| [Microsoft.Data.SqlClient](https://aka.ms/sqlclientproject) | `Microsoft.Data.SqlClient.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Caching.Abstractions](https://dot.net/) | `Microsoft.Extensions.Caching.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Caching.Memory](https://dot.net/) | `Microsoft.Extensions.Caching.Memory.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration.Abstractions](https://dot.net/) | `Microsoft.Extensions.Configuration.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration.Binder](https://dot.net/) | `Microsoft.Extensions.Configuration.Binder.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration.CommandLine](https://dot.net/) | `Microsoft.Extensions.Configuration.CommandLine.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration.EnvironmentVariables](https://dot.net/) | `Microsoft.Extensions.Configuration.EnvironmentVariables.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration.FileExtensions](https://dot.net/) | `Microsoft.Extensions.Configuration.FileExtensions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration.Json](https://dot.net/) | `Microsoft.Extensions.Configuration.Json.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration.UserSecrets](https://dot.net/) | `Microsoft.Extensions.Configuration.UserSecrets.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Configuration](https://dot.net/) | `Microsoft.Extensions.Configuration.dll` | Microsoft | MIT |
| [Microsoft.Extensions.DependencyInjection.Abstractions](https://dot.net/) | `Microsoft.Extensions.DependencyInjection.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.DependencyInjection](https://dot.net/) | `Microsoft.Extensions.DependencyInjection.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Diagnostics.Abstractions](https://dot.net/) | `Microsoft.Extensions.Diagnostics.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Diagnostics](https://dot.net/) | `Microsoft.Extensions.Diagnostics.dll` | Microsoft | MIT |
| [Microsoft.Extensions.FileProviders.Abstractions](https://dot.net/) | `Microsoft.Extensions.FileProviders.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.FileProviders.Physical](https://dot.net/) | `Microsoft.Extensions.FileProviders.Physical.dll` | Microsoft | MIT |
| [Microsoft.Extensions.FileSystemGlobbing](https://dot.net/) | `Microsoft.Extensions.FileSystemGlobbing.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Hosting.Abstractions](https://dot.net/) | `Microsoft.Extensions.Hosting.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Hosting.Systemd](https://dot.net/) | `Microsoft.Extensions.Hosting.Systemd.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Hosting.WindowsServices](https://dot.net/) | `Microsoft.Extensions.Hosting.WindowsServices.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Hosting](https://dot.net/) | `Microsoft.Extensions.Hosting.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Http](https://dot.net/) | `Microsoft.Extensions.Http.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Logging.Abstractions](https://dot.net/) | `Microsoft.Extensions.Logging.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Logging.Configuration](https://dot.net/) | `Microsoft.Extensions.Logging.Configuration.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Logging.Console](https://dot.net/) | `Microsoft.Extensions.Logging.Console.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Logging.Debug](https://dot.net/) | `Microsoft.Extensions.Logging.Debug.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Logging.EventLog](https://dot.net/) | `Microsoft.Extensions.Logging.EventLog.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Logging.EventSource](https://dot.net/) | `Microsoft.Extensions.Logging.EventSource.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Logging](https://dot.net/) | `Microsoft.Extensions.Logging.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Options.ConfigurationExtensions](https://dot.net/) | `Microsoft.Extensions.Options.ConfigurationExtensions.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Options](https://dot.net/) | `Microsoft.Extensions.Options.dll` | Microsoft | MIT |
| [Microsoft.Extensions.Primitives](https://dot.net/) | `Microsoft.Extensions.Primitives.dll` | Microsoft | MIT |
| [Microsoft.Identity.Client.Extensions.Msal](https://go.microsoft.com/fwlink/?linkid=844761) | `Microsoft.Identity.Client.Extensions.Msal.dll` | Microsoft | MIT |
| [Microsoft.Identity.Client](https://go.microsoft.com/fwlink/?linkid=844761) | `Microsoft.Identity.Client.dll` | Microsoft | MIT |
| [Microsoft.IdentityModel.Abstractions](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | `Microsoft.IdentityModel.Abstractions.dll` | Microsoft | MIT |
| [Microsoft.IdentityModel.JsonWebTokens](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | `Microsoft.IdentityModel.JsonWebTokens.dll` | Microsoft | MIT |
| [Microsoft.IdentityModel.Logging](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | `Microsoft.IdentityModel.Logging.dll` | Microsoft | MIT |
| [Microsoft.IdentityModel.Protocols.OpenIdConnect](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | `Microsoft.IdentityModel.Protocols.OpenIdConnect.dll` | Microsoft | MIT |
| [Microsoft.IdentityModel.Protocols](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | `Microsoft.IdentityModel.Protocols.dll` | Microsoft | MIT |
| [Microsoft.IdentityModel.Tokens](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | `Microsoft.IdentityModel.Tokens.dll` | Microsoft | MIT |
| [Microsoft.SqlServer.Server](https://aka.ms/sqlclientproject) | `Microsoft.SqlServer.Server.dll` | Microsoft | MIT |
| [Microsoft.VisualStudio.Threading.Only](https://microsoft.github.io/vs-threading/) | `Microsoft.VisualStudio.Threading.dll` | Microsoft | MIT |
| [Microsoft.VisualStudio.Validation](https://github.com/Microsoft/vs-validation) | `Microsoft.VisualStudio.Validation.dll` | Microsoft | MIT |
| [Newtonsoft.Json](https://www.newtonsoft.com/json) | `Newtonsoft.Json.dll` | James Newton-King | MIT |
| [NLog.Extensions.Logging](https://github.com/NLog/NLog.Extensions.Logging) | `NLog.Extensions.Logging.dll` | Julian Verdurmen | BSD-2-Clause |
| [NLog](https://nlog-project.org/) | `NLog.dll` | Jarek Kowalski,Kim Christensen,Julian Verdurmen | BSD-3-Clause |
| [Npgsql](https://github.com/npgsql/npgsql) | `Npgsql.dll` | Shay Rojansky,Nikita Kazmin,Brar Piening,Nino Floris,Yoh Deadfall,Austin Drenski,Emil Lenngren,Francisco Figueiredo Jr.,Kenji Uno | PostgreSQL |
| [ParquetSharp](https://github.com/G-Research/ParquetSharp) | `ParquetSharp.dll`, `ParquetSharpNative.dll` | G-Research | Apache-2.0 |
| [Polly.Core](https://github.com/App-vNext/Polly) | `Polly.Core.dll` | Michael Wolfenden, App vNext | BSD-3-Clause |
| [Polly](https://github.com/App-vNext/Polly) | `Polly.dll` | Michael Wolfenden, App vNext | BSD-3-Clause |
| [System.ClientModel](https://github.com/Azure/azure-sdk-for-net/blob/System.ClientModel_1.14.0/sdk/core/System.ClientModel/README.md) | `System.ClientModel.dll` | Microsoft | MIT |
| [System.Configuration.ConfigurationManager](https://dot.net/) | `System.Configuration.ConfigurationManager.dll` | Microsoft | MIT |
| [System.Diagnostics.DiagnosticSource](https://dot.net/) | `System.Diagnostics.DiagnosticSource.dll` | Microsoft | MIT |
| [System.Diagnostics.EventLog](https://dot.net/) | `System.Diagnostics.EventLog.Messages.dll`, `System.Diagnostics.EventLog.dll` | Microsoft | MIT |
| [System.Formats.Asn1](https://dot.net/) | `System.Formats.Asn1.dll` | Microsoft | MIT |
| [System.IdentityModel.Tokens.Jwt](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | `System.IdentityModel.Tokens.Jwt.dll` | Microsoft | MIT |
| [System.IO.Hashing](https://dot.net/) | `System.IO.Hashing.dll` | Microsoft | MIT |
| [System.Memory.Data](https://dot.net/) | `System.Memory.Data.dll` | Microsoft | MIT |
| [System.Security.Cryptography.Pkcs](https://dot.net/) | `System.Security.Cryptography.Pkcs.dll` | Microsoft | MIT |
| [System.Security.Cryptography.ProtectedData](https://dot.net/) | `System.Security.Cryptography.ProtectedData.dll` | Microsoft | MIT |
| [System.ServiceProcess.ServiceController](https://dot.net/) | `System.ServiceProcess.ServiceController.dll` | Microsoft | MIT |
| [System.Threading.RateLimiting](https://dot.net/) | `System.Threading.RateLimiting.dll` | Microsoft | MIT |

## Copyright notices

- Apache.Arrow: Copyright 2016-2025 The Apache Software Foundation
- AWSSDK.Core: its package declares no copyright notice (authors: Amazon Web Services)
- AWSSDK.Extensions.Numerics: its package declares no copyright notice (authors: Amazon Web Services)
- AWSSDK.S3: its package declares no copyright notice (authors: Amazon Web Services)
- AWSSDK.SecurityToken: its package declares no copyright notice (authors: Amazon Web Services)
- Azure.Core: © Microsoft Corporation. All rights reserved.
- Azure.Identity: © Microsoft Corporation. All rights reserved.
- Azure.Storage.Blobs: © Microsoft Corporation. All rights reserved.
- Azure.Storage.Common: © Microsoft Corporation. All rights reserved.
- Azure.Storage.Files.DataLake: © Microsoft Corporation. All rights reserved.
- Dapper: 2019 Stack Exchange, Inc.
- FastMember: Copyright © Marc Gravell 2012-2016
- Microsoft.Bcl.AsyncInterfaces: © Microsoft Corporation. All rights reserved.
- Microsoft.Bcl.Cryptography: © Microsoft Corporation. All rights reserved.
- Microsoft.Data.SqlClient.Extensions.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Data.SqlClient.Internal.Logging: © Microsoft Corporation. All rights reserved.
- Microsoft.Data.SqlClient.SNI.runtime: © Microsoft Corporation. All rights reserved.
- Microsoft.Data.SqlClient: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Caching.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Caching.Memory: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration.Binder: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration.CommandLine: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration.EnvironmentVariables: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration.FileExtensions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration.Json: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration.UserSecrets: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Configuration: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.DependencyInjection.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.DependencyInjection: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Diagnostics.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Diagnostics: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.FileProviders.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.FileProviders.Physical: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.FileSystemGlobbing: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Hosting.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Hosting.Systemd: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Hosting.WindowsServices: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Hosting: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Http: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Logging.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Logging.Configuration: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Logging.Console: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Logging.Debug: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Logging.EventLog: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Logging.EventSource: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Logging: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Options.ConfigurationExtensions: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Options: © Microsoft Corporation. All rights reserved.
- Microsoft.Extensions.Primitives: © Microsoft Corporation. All rights reserved.
- Microsoft.Identity.Client.Extensions.Msal: © Microsoft Corporation. All rights reserved.
- Microsoft.Identity.Client: © Microsoft Corporation. All rights reserved.
- Microsoft.IdentityModel.Abstractions: © Microsoft Corporation. All rights reserved.
- Microsoft.IdentityModel.JsonWebTokens: © Microsoft Corporation. All rights reserved.
- Microsoft.IdentityModel.Logging: © Microsoft Corporation. All rights reserved.
- Microsoft.IdentityModel.Protocols.OpenIdConnect: © Microsoft Corporation. All rights reserved.
- Microsoft.IdentityModel.Protocols: © Microsoft Corporation. All rights reserved.
- Microsoft.IdentityModel.Tokens: © Microsoft Corporation. All rights reserved.
- Microsoft.SqlServer.Server: © Microsoft Corporation. All rights reserved.
- Microsoft.VisualStudio.Threading.Only: © Microsoft Corporation. All rights reserved.
- Microsoft.VisualStudio.Validation: © Microsoft Corporation. All rights reserved.
- Newtonsoft.Json: Copyright © James Newton-King 2008
- NLog.Extensions.Logging: Copyright (c) 2004-2026 NLog Project - https://nlog-project.org/
- NLog: Copyright (c) 2004-2026 NLog Project - https://nlog-project.org/
- Npgsql: Copyright 2025 © The Npgsql Development Team
- ParquetSharp: Copyright G-Research 2021
- Polly.Core: Copyright (c) 2015-2026, App vNext
- Polly: Copyright (c) 2015-2026, App vNext
- System.ClientModel: © Microsoft Corporation. All rights reserved.
- System.Configuration.ConfigurationManager: © Microsoft Corporation. All rights reserved.
- System.Diagnostics.DiagnosticSource: © Microsoft Corporation. All rights reserved.
- System.Diagnostics.EventLog: © Microsoft Corporation. All rights reserved.
- System.Formats.Asn1: © Microsoft Corporation. All rights reserved.
- System.IdentityModel.Tokens.Jwt: © Microsoft Corporation. All rights reserved.
- System.IO.Hashing: © Microsoft Corporation. All rights reserved.
- System.Memory.Data: © Microsoft Corporation. All rights reserved.
- System.Security.Cryptography.Pkcs: © Microsoft Corporation. All rights reserved.
- System.Security.Cryptography.ProtectedData: © Microsoft Corporation. All rights reserved.
- System.ServiceProcess.ServiceController: © Microsoft Corporation. All rights reserved.
- System.Threading.RateLimiting: © Microsoft Corporation. All rights reserved.

Some of these packages also carry notices for code they incorporate from other projects (Microsoft's
`THIRD-PARTY-NOTICES.TXT` and `NOTICE` files), inside each package as it is published on nuget.org.

## Libraries inside ParquetSharpNative

ParquetSharp's native library (`ParquetSharpNative.dll` on Windows, `ParquetSharpNative.so` on Linux,
`ParquetSharpNative.dylib` on macOS) has these libraries built into it. Versions are given where the library itself
reports one.

| Library | Version | Licence | Copyright notice |
|---|---|---|---|
| Apache Arrow and Apache Parquet C++ | 25.0.1 | Apache-2.0 | The Apache Software Foundation |
| Apache Thrift | | Apache-2.0 | Copyright (C) 2006 - 2019, The Apache Software Foundation |
| OpenSSL (libcrypto) | 3.6.4 | Apache-2.0 | The OpenSSL Project Authors |
| zlib | 1.3.2 | zlib | (C) 1995-2026 Jean-loup Gailly and Mark Adler |
| Zstandard | | BSD-3-Clause | Copyright (c) Meta Platforms, Inc. and affiliates. All rights reserved. |
| LZ4 | 1.10.0 (Linux, macOS) | BSD-2-Clause | Copyright (c) 2011-2016, Yann Collet |
| Snappy | | BSD-3-Clause | Copyright 2011, Google Inc. |
| Brotli | | MIT | Copyright (c) 2009, 2010, 2013-2016 by the Brotli Authors. |
| bzip2 (libbzip2) | 1.0.8 | bzip2 | copyright (C) 1996-2019 Julian R Seward |
| jemalloc (Linux and macOS only) | | BSD-2-Clause | Copyright (C) 2002-2017 Jason Evans, 2007-2012 Mozilla Foundation, 2009-2017 Facebook, Inc. |
| mimalloc (Linux and macOS only) | | MIT | Copyright (c) 2019 Microsoft Corporation, Daan Leijen |

The Apache Arrow C++ library also contains code taken from other projects (for example RapidJSON, xxHash and
double-conversion), which Apache Arrow's own `LICENSE.txt` lists with their licences. ParquetSharp's package carries
only the Apache License text, reproduced below.

## Apache License, Version 2.0

The licence of Apache.Arrow, AWSSDK.Core, AWSSDK.Extensions.Numerics, AWSSDK.S3, AWSSDK.SecurityToken, Dapper, FastMember, ParquetSharp, and of the Apache Arrow and
Apache Parquet C++ code, Apache Thrift and OpenSSL in ParquetSharp's native library (`ParquetSharpNative`), as ParquetSharp distributes it:

```text
                                 Apache License
                           Version 2.0, January 2004
                        http://www.apache.org/licenses/

   TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

   1. Definitions.

      "License" shall mean the terms and conditions for use, reproduction,
      and distribution as defined by Sections 1 through 9 of this document.

      "Licensor" shall mean the copyright owner or entity authorized by
      the copyright owner that is granting the License.

      "Legal Entity" shall mean the union of the acting entity and all
      other entities that control, are controlled by, or are under common
      control with that entity. For the purposes of this definition,
      "control" means (i) the power, direct or indirect, to cause the
      direction or management of such entity, whether by contract or
      otherwise, or (ii) ownership of fifty percent (50%) or more of the
      outstanding shares, or (iii) beneficial ownership of such entity.

      "You" (or "Your") shall mean an individual or Legal Entity
      exercising permissions granted by this License.

      "Source" form shall mean the preferred form for making modifications,
      including but not limited to software source code, documentation
      source, and configuration files.

      "Object" form shall mean any form resulting from mechanical
      transformation or translation of a Source form, including but
      not limited to compiled object code, generated documentation,
      and conversions to other media types.

      "Work" shall mean the work of authorship, whether in Source or
      Object form, made available under the License, as indicated by a
      copyright notice that is included in or attached to the work
      (an example is provided in the Appendix below).

      "Derivative Works" shall mean any work, whether in Source or Object
      form, that is based on (or derived from) the Work and for which the
      editorial revisions, annotations, elaborations, or other modifications
      represent, as a whole, an original work of authorship. For the purposes
      of this License, Derivative Works shall not include works that remain
      separable from, or merely link (or bind by name) to the interfaces of,
      the Work and Derivative Works thereof.

      "Contribution" shall mean any work of authorship, including
      the original version of the Work and any modifications or additions
      to that Work or Derivative Works thereof, that is intentionally
      submitted to Licensor for inclusion in the Work by the copyright owner
      or by an individual or Legal Entity authorized to submit on behalf of
      the copyright owner. For the purposes of this definition, "submitted"
      means any form of electronic, verbal, or written communication sent
      to the Licensor or its representatives, including but not limited to
      communication on electronic mailing lists, source code control systems,
      and issue tracking systems that are managed by, or on behalf of, the
      Licensor for the purpose of discussing and improving the Work, but
      excluding communication that is conspicuously marked or otherwise
      designated in writing by the copyright owner as "Not a Contribution."

      "Contributor" shall mean Licensor and any individual or Legal Entity
      on behalf of whom a Contribution has been received by Licensor and
      subsequently incorporated within the Work.

   2. Grant of Copyright License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      copyright license to reproduce, prepare Derivative Works of,
      publicly display, publicly perform, sublicense, and distribute the
      Work and such Derivative Works in Source or Object form.

   3. Grant of Patent License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      (except as stated in this section) patent license to make, have made,
      use, offer to sell, sell, import, and otherwise transfer the Work,
      where such license applies only to those patent claims licensable
      by such Contributor that are necessarily infringed by their
      Contribution(s) alone or by combination of their Contribution(s)
      with the Work to which such Contribution(s) was submitted. If You
      institute patent litigation against any entity (including a
      cross-claim or counterclaim in a lawsuit) alleging that the Work
      or a Contribution incorporated within the Work constitutes direct
      or contributory patent infringement, then any patent licenses
      granted to You under this License for that Work shall terminate
      as of the date such litigation is filed.

   4. Redistribution. You may reproduce and distribute copies of the
      Work or Derivative Works thereof in any medium, with or without
      modifications, and in Source or Object form, provided that You
      meet the following conditions:

      (a) You must give any other recipients of the Work or
          Derivative Works a copy of this License; and

      (b) You must cause any modified files to carry prominent notices
          stating that You changed the files; and

      (c) You must retain, in the Source form of any Derivative Works
          that You distribute, all copyright, patent, trademark, and
          attribution notices from the Source form of the Work,
          excluding those notices that do not pertain to any part of
          the Derivative Works; and

      (d) If the Work includes a "NOTICE" text file as part of its
          distribution, then any Derivative Works that You distribute must
          include a readable copy of the attribution notices contained
          within such NOTICE file, excluding those notices that do not
          pertain to any part of the Derivative Works, in at least one
          of the following places: within a NOTICE text file distributed
          as part of the Derivative Works; within the Source form or
          documentation, if provided along with the Derivative Works; or,
          within a display generated by the Derivative Works, if and
          wherever such third-party notices normally appear. The contents
          of the NOTICE file are for informational purposes only and
          do not modify the License. You may add Your own attribution
          notices within Derivative Works that You distribute, alongside
          or as an addendum to the NOTICE text from the Work, provided
          that such additional attribution notices cannot be construed
          as modifying the License.

      You may add Your own copyright statement to Your modifications and
      may provide additional or different license terms and conditions
      for use, reproduction, or distribution of Your modifications, or
      for any such Derivative Works as a whole, provided Your use,
      reproduction, and distribution of the Work otherwise complies with
      the conditions stated in this License.

   5. Submission of Contributions. Unless You explicitly state otherwise,
      any Contribution intentionally submitted for inclusion in the Work
      by You to the Licensor shall be under the terms and conditions of
      this License, without any additional terms or conditions.
      Notwithstanding the above, nothing herein shall supersede or modify
      the terms of any separate license agreement you may have executed
      with Licensor regarding such Contributions.

   6. Trademarks. This License does not grant permission to use the trade
      names, trademarks, service marks, or product names of the Licensor,
      except as required for reasonable and customary use in describing the
      origin of the Work and reproducing the content of the NOTICE file.

   7. Disclaimer of Warranty. Unless required by applicable law or
      agreed to in writing, Licensor provides the Work (and each
      Contributor provides its Contributions) on an "AS IS" BASIS,
      WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
      implied, including, without limitation, any warranties or conditions
      of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
      PARTICULAR PURPOSE. You are solely responsible for determining the
      appropriateness of using or redistributing the Work and assume any
      risks associated with Your exercise of permissions under this License.

   8. Limitation of Liability. In no event and under no legal theory,
      whether in tort (including negligence), contract, or otherwise,
      unless required by applicable law (such as deliberate and grossly
      negligent acts) or agreed to in writing, shall any Contributor be
      liable to You for damages, including any direct, indirect, special,
      incidental, or consequential damages of any character arising as a
      result of this License or out of the use or inability to use the
      Work (including but not limited to damages for loss of goodwill,
      work stoppage, computer failure or malfunction, or any and all
      other commercial damages or losses), even if such Contributor
      has been advised of the possibility of such damages.

   9. Accepting Warranty or Additional Liability. While redistributing
      the Work or Derivative Works thereof, You may choose to offer,
      and charge a fee for, acceptance of support, warranty, indemnity,
      or other liability obligations and/or rights consistent with this
      License. However, in accepting such obligations, You may act only
      on Your own behalf and on Your sole responsibility, not on behalf
      of any other Contributor, and only if You agree to indemnify,
      defend, and hold each Contributor harmless for any liability
      incurred by, or claims asserted against, such Contributor by reason
      of your accepting any such warranty or additional liability.

   END OF TERMS AND CONDITIONS

   APPENDIX: How to apply the Apache License to your work.

      To apply the Apache License to your work, attach the following
      boilerplate notice, with the fields enclosed by brackets "[]"
      replaced with your own identifying information. (Don't include
      the brackets!)  The text should be enclosed in the appropriate
      comment syntax for the file format. We also recommend that a
      file or class name and description of purpose be included on the
      same "printed page" as the copyright notice for easier
      identification within third-party archives.

   Copyright [yyyy] [name of copyright owner]

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
```

Apache.Arrow's licence file adds this notice for the code it includes:

```text
--------------------------------------------------------------------------------
This product includes code from FlatBuffers:

* src/Apache.Arrow/Flatbuf/FlatBuffers/

Copyright: (C) 2014 Google Inc.
Home page: https://github.com/google/flatbuffers/
Origin: https://github.com/google/flatbuffers/tree/v23.5.9/net/FlatBuffers
License: https://www.apache.org/licenses/LICENSE-2.0
```

Apache Thrift's notice:

```text
Apache Thrift
Copyright (C) 2006 - 2019, The Apache Software Foundation

This product includes software developed at
The Apache Software Foundation (http://www.apache.org/).

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

     http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
```

## MIT License

The licence of Azure.Core, Azure.Identity, Azure.Storage.Blobs, Azure.Storage.Common, Azure.Storage.Files.DataLake, Microsoft.Bcl.AsyncInterfaces, Microsoft.Bcl.Cryptography, Microsoft.Data.SqlClient.Extensions.Abstractions, Microsoft.Data.SqlClient.Internal.Logging, Microsoft.Data.SqlClient, Microsoft.Extensions.Caching.Abstractions, Microsoft.Extensions.Caching.Memory, Microsoft.Extensions.Configuration.Abstractions, Microsoft.Extensions.Configuration.Binder, Microsoft.Extensions.Configuration.CommandLine, Microsoft.Extensions.Configuration.EnvironmentVariables, Microsoft.Extensions.Configuration.FileExtensions, Microsoft.Extensions.Configuration.Json, Microsoft.Extensions.Configuration.UserSecrets, Microsoft.Extensions.Configuration, Microsoft.Extensions.DependencyInjection.Abstractions, Microsoft.Extensions.DependencyInjection, Microsoft.Extensions.Diagnostics.Abstractions, Microsoft.Extensions.Diagnostics, Microsoft.Extensions.FileProviders.Abstractions, Microsoft.Extensions.FileProviders.Physical, Microsoft.Extensions.FileSystemGlobbing, Microsoft.Extensions.Hosting.Abstractions, Microsoft.Extensions.Hosting.Systemd, Microsoft.Extensions.Hosting.WindowsServices, Microsoft.Extensions.Hosting, Microsoft.Extensions.Http, Microsoft.Extensions.Logging.Abstractions, Microsoft.Extensions.Logging.Configuration, Microsoft.Extensions.Logging.Console, Microsoft.Extensions.Logging.Debug, Microsoft.Extensions.Logging.EventLog, Microsoft.Extensions.Logging.EventSource, Microsoft.Extensions.Logging, Microsoft.Extensions.Options.ConfigurationExtensions, Microsoft.Extensions.Options, Microsoft.Extensions.Primitives, Microsoft.Identity.Client.Extensions.Msal, Microsoft.Identity.Client, Microsoft.IdentityModel.Abstractions, Microsoft.IdentityModel.JsonWebTokens, Microsoft.IdentityModel.Logging, Microsoft.IdentityModel.Protocols.OpenIdConnect, Microsoft.IdentityModel.Protocols, Microsoft.IdentityModel.Tokens, Microsoft.SqlServer.Server, Microsoft.VisualStudio.Threading.Only, Microsoft.VisualStudio.Validation, Newtonsoft.Json, System.ClientModel, System.Configuration.ConfigurationManager, System.Diagnostics.DiagnosticSource, System.Diagnostics.EventLog, System.Formats.Asn1, System.IdentityModel.Tokens.Jwt, System.IO.Hashing, System.Memory.Data, System.Security.Cryptography.Pkcs, System.Security.Cryptography.ProtectedData, System.ServiceProcess.ServiceController, System.Threading.RateLimiting.

Newtonsoft.Json's licence, as its package distributes it:

```text
The MIT License (MIT)

Copyright (c) 2007 James Newton-King

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

Microsoft.Bcl.Cryptography, Microsoft.Extensions.Caching.Abstractions, Microsoft.Extensions.Caching.Memory, System.Configuration.ConfigurationManager, System.Security.Cryptography.ProtectedData distribute this licence file:

```text
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

Brotli's licence, in ParquetSharp's native library:

```text
Copyright (c) 2009, 2010, 2013-2016 by the Brotli Authors.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.  IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

mimalloc's licence, in ParquetSharp's native library on Linux and macOS:

```text
MIT License

Copyright (c) 2019 Microsoft Corporation, Daan Leijen

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

The others ship no licence file; the MIT License's text, under the copyright notice of each (above):

```text
MIT License

Copyright (c) <the package's copyright notice>

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## BSD 3-Clause License

Polly's and Polly.Core's licence, as their packages distribute it:

```text
BSD 3-Clause License

Copyright (c) 2015-2025, App vNext

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

Zstandard's licence, in ParquetSharp's native library:

```text
BSD License

For Zstandard software

Copyright (c) Meta Platforms, Inc. and affiliates. All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

 * Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

 * Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

 * Neither the name Facebook, nor Meta, nor the names of its contributors may
   be used to endorse or promote products derived from this software without
   specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

Snappy's licence, in ParquetSharp's native library:

```text
Copyright 2011, Google Inc.
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

    * Redistributions of source code must retain the above copyright notice,
      this list of conditions and the following disclaimer.
    * Redistributions in binary form must reproduce the above copyright notice,
      this list of conditions and the following disclaimer in the documentation
      and/or other materials provided with the distribution.
    * Neither the name of Google Inc. nor the names of its contributors may be
      used to endorse or promote products derived from this software without
      specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

NLog's licence (its package ships no licence file; the standard text, with its copyright notice):

```text
BSD 3-Clause License

Copyright (c) 2004-2026 NLog Project - https://nlog-project.org/

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## BSD 2-Clause License

NLog.Extensions.Logging's licence (its package ships no licence file; the standard text, with its copyright notice):

```text
BSD 2-Clause License

Copyright (c) 2004-2026 NLog Project - https://nlog-project.org/

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

LZ4's licence, in ParquetSharp's native library:

```text
LZ4 Library
Copyright (c) 2011-2016, Yann Collet
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

* Redistributions of source code must retain the above copyright notice, this
  list of conditions and the following disclaimer.

* Redistributions in binary form must reproduce the above copyright notice, this
  list of conditions and the following disclaimer in the documentation and/or
  other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

jemalloc's licence, in ParquetSharp's native library on Linux and macOS:

```text
Copyright (C) 2002-2017 Jason Evans <jasone@canonware.com>.
All rights reserved.
Copyright (C) 2007-2012 Mozilla Foundation.  All rights reserved.
Copyright (C) 2009-2017 Facebook, Inc.  All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:
1. Redistributions of source code must retain the above copyright notice(s),
   this list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice(s),
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDER(S) ``AS IS'' AND ANY EXPRESS
OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF
MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED.  IN NO
EVENT SHALL THE COPYRIGHT HOLDER(S) BE LIABLE FOR ANY DIRECT, INDIRECT,
INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR
PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF
LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE
OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF
ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## zlib License

zlib's licence, in ParquetSharp's native library:

```text
Copyright notice:

 (C) 1995-2026 Jean-loup Gailly and Mark Adler

  This software is provided 'as-is', without any express or implied
  warranty.  In no event will the authors be held liable for any damages
  arising from the use of this software.

  Permission is granted to anyone to use this software for any purpose,
  including commercial applications, and to alter it and redistribute it
  freely, subject to the following restrictions:

  1. The origin of this software must not be misrepresented; you must not
     claim that you wrote the original software. If you use this software
     in a product, an acknowledgment in the product documentation would be
     appreciated but is not required.
  2. Altered source versions must be plainly marked as such, and must not be
     misrepresented as being the original software.
  3. This notice may not be removed or altered from any source distribution.

  Jean-loup Gailly        Mark Adler
  jloup@gzip.org          madler@alumni.caltech.edu
```

## bzip2 License

bzip2's licence, in ParquetSharp's native library:

```text
This program, "bzip2", the associated library "libbzip2", and all
documentation, are copyright (C) 1996-2019 Julian R Seward.  All
rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:

1. Redistributions of source code must retain the above copyright
   notice, this list of conditions and the following disclaimer.

2. The origin of this software must not be misrepresented; you must 
   not claim that you wrote the original software.  If you use this 
   software in a product, an acknowledgment in the product 
   documentation would be appreciated but is not required.

3. Altered source versions must be plainly marked as such, and must
   not be misrepresented as being the original software.

4. The name of the author may not be used to endorse or promote 
   products derived from this software without specific prior written 
   permission.

THIS SOFTWARE IS PROVIDED BY THE AUTHOR ``AS IS'' AND ANY EXPRESS
OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
ARE DISCLAIMED.  IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR ANY
DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE
GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING
NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

Julian Seward, jseward@acm.org
bzip2/libbzip2 version 1.0.8 of 13 July 2019
```

## PostgreSQL License

Npgsql's licence. Its package ships no licence file and declares the PostgreSQL License (`PostgreSQL`) and the
copyright notice "Copyright 2025 © The Npgsql Development Team"; the PostgreSQL License's standard text, with that
copyright notice and holder:

```text
PostgreSQL License

Copyright 2025 © The Npgsql Development Team

Permission to use, copy, modify, and distribute this software and its
documentation for any purpose, without fee, and without a written agreement is
hereby granted, provided that the above copyright notice and this paragraph and
the following two paragraphs appear in all copies.

IN NO EVENT SHALL THE NPGSQL DEVELOPMENT TEAM BE LIABLE TO ANY PARTY FOR DIRECT,
INDIRECT, SPECIAL, INCIDENTAL, OR CONSEQUENTIAL DAMAGES, INCLUDING LOST PROFITS,
ARISING OUT OF THE USE OF THIS SOFTWARE AND ITS DOCUMENTATION, EVEN IF THE NPGSQL
DEVELOPMENT TEAM HAS BEEN ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

THE NPGSQL DEVELOPMENT TEAM SPECIFICALLY DISCLAIMS ANY WARRANTIES, INCLUDING, BUT
NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A
PARTICULAR PURPOSE. THE SOFTWARE PROVIDED HEREUNDER IS ON AN "AS IS" BASIS, AND
THE NPGSQL DEVELOPMENT TEAM HAS NO OBLIGATIONS TO PROVIDE MAINTENANCE, SUPPORT,
UPDATES, ENHANCEMENTS, OR MODIFICATIONS.
```

## Microsoft Software License Terms: Microsoft.Data.SqlClient.SNI

The licence of Microsoft.Data.SqlClient.SNI.runtime (`Microsoft.Data.SqlClient.SNI.dll`), as its package distributes it:

```text
MICROSOFT SOFTWARE LICENSE TERMS

MICROSOFT.DATA.SQLCLIENT.SNI LIBRARY

These license terms are an agreement between you and Microsoft Corporation (or based on where you live, one of its affiliates). They apply to the software named above. The terms also apply to any Microsoft services or updates for the software, except to the extent those have different terms.

IF YOU COMPLY WITH THESE LICENSE TERMS, YOU HAVE THE RIGHTS BELOW.

1.  INSTALLATION AND USE RIGHTS.
    You may install and use any number of copies of the software to develop and test your applications. 
2.  THIRD PARTY COMPONENTS. The software may include third party components with separate legal notices or governed by other agreements, as may be described in the ThirdPartyNotices file(s) accompanying the software.
3.  ADDITIONAL LICENSING REQUIREMENTS AND/OR USE RIGHTS.
    a. DISTRIBUTABLE CODE.  The software is comprised of Distributable Code. "Distributable Code" is code that you are permitted to distribute in applications you develop if you comply with the terms below.
       i. Right to Use and Distribute.
          * You may copy and distribute the object code form of the software.
          * Third Party Distribution. You may permit distributors of your applications to copy and distribute the Distributable Code as part of those applications.
      ii. Distribution Requirements. For any Distributable Code you distribute, you must
          * use the Distributable Code in your applications and not as a standalone distribution;
          * require distributors and external end users to agree to terms that protect it at least as much as this agreement; and
          * indemnify, defend, and hold harmless Microsoft from any claims, including attorneys' fees, related to the distribution or use of your applications, except to the extent that any claim is based solely on the unmodified Distributable Code.
     iii. Distribution Restrictions. You may not
          * use Microsoft's trademarks in your applications' names or in a way that suggests your applications come from or are endorsed by Microsoft; or
          * modify or distribute the source code of any Distributable Code so that any part of it becomes subject to an Excluded License. An "Excluded License" is one that requires, as a condition of use, modification or distribution of code, that (i) it be disclosed or distributed in source code form; or (ii) others have the right to modify it.
4.  DATA.
    a. Data Collection. Some features in the software may enable collection of data from users of your applications that access or use the software. If you use these features to enable data collection in your applications, you must comply with applicable law, including getting any required user consent, and maintain a prominent privacy policy that accurately informs users about how you use, collect, and share their data. You agree to comply with all applicable provisions of the Microsoft Privacy Statement at [https://go.microsoft.com/fwlink/?LinkId=521839].
5.  SCOPE OF LICENSE. The software is licensed, not sold. This agreement only gives you some rights to use the software. Microsoft reserves all other rights. Unless applicable law gives you more rights despite this limitation, you may use the software only as expressly permitted in this agreement. In doing so, you must comply with any technical limitations in the software that only allow you to use it in certain ways. You may not
    * work around any technical limitations in the software;
    * reverse engineer, decompile or disassemble the software, or otherwise attempt to derive the source code for the software, except and to the extent required by third party licensing terms governing use of certain open source components that may be included in the software;
    * remove, minimize, block or modify any notices of Microsoft or its suppliers in the software;
    * use the software in any way that is against the law; or
    * share, publish, rent or lease the software, provide the software as a stand-alone offering for others to use, or transfer the software or this agreement to any third party.
6.  EXPORT RESTRICTIONS. You must comply with all domestic and international export laws and regulations that apply to the software, which include restrictions on destinations, end users, and end use. For further information on export restrictions, visit www.microsoft.com/exporting.  
7.  SUPPORT SERVICES. Because this software is "as is," we may not provide support services for it.
8.  ENTIRE AGREEMENT. This agreement, and the terms for supplements, updates, Internet-based services and support services that you use, are the entire agreement for the software and support services.
9.  APPLICABLE LAW.  If you acquired the software in the United States, Washington law applies to interpretation of and claims for breach of this agreement, and the laws of the state where you live apply to all other claims. If you acquired the software in any other country, its laws apply.
10. CONSUMER RIGHTS; REGIONAL VARIATIONS. This agreement describes certain legal rights. You may have other rights, including consumer rights, under the laws of your state or country. Separate and apart from your relationship with Microsoft, you may also have rights with respect to the party from which you acquired the software. This agreement does not change those other rights if the laws of your state or country do not permit it to do so. For example, if you acquired the software in one of the below regions, or mandatory country law applies, then the following provisions apply to you:
    a) Australia. You have statutory guarantees under the Australian Consumer Law and nothing in this agreement is intended to affect those rights.
    b) Canada. If you acquired this software in Canada, you may stop receiving updates by turning off the automatic update feature, disconnecting your device from the Internet (if and when you re-connect to the Internet, however, the software will resume checking for and installing updates), or uninstalling the software. The product documentation, if any, may also specify how to turn off updates for your specific device or software.
    c) Germany and Austria.
       (i) Warranty. The software will perform substantially as described in any Microsoft materials that accompany it. However, Microsoft gives no contractual guarantee in relation to the software.
       (ii) Limitation of Liability. In case of intentional conduct, gross negligence, claims based on the Product Liability Act, as well as in case of death or personal or physical injury, Microsoft is liable according to the statutory law.
    Subject to the foregoing clause (ii), Microsoft will only be liable for slight negligence if Microsoft is in breach of such material contractual obligations, the fulfillment of which facilitate the due performance of this agreement, the breach of which would endanger the purpose of this agreement and the compliance with which a party may constantly trust in (so-called "cardinal obligations"). In other cases of slight negligence, Microsoft will not be liable for slight negligence
11. DISCLAIMER OF WARRANTY. THE SOFTWARE IS LICENSED "AS-IS." YOU BEAR THE RISK OF USING IT. MICROSOFT GIVES NO EXPRESS WARRANTIES, GUARANTEES OR CONDITIONS. TO THE EXTENT PERMITTED UNDER YOUR LOCAL LAWS, MICROSOFT EXCLUDES THE IMPLIED WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NON-INFRINGEMENT.
12. LIMITATION ON AND EXCLUSION OF REMEDIES AND DAMAGES. YOU CAN RECOVER FROM MICROSOFT AND ITS SUPPLIERS ONLY DIRECT DAMAGES UP TO U.S. $5.00. YOU CANNOT RECOVER ANY OTHER DAMAGES, INCLUDING CONSEQUENTIAL, LOST PROFITS, SPECIAL, INDIRECT OR INCIDENTAL DAMAGES.
    This limitation applies to (a) anything related to the software, services, content (including code) on third party Internet sites, or third party applications; and (b) claims for breach of contract, breach of warranty, guarantee or condition, strict liability, negligence, or other tort to the extent permitted by applicable law.
    It also applies even if Microsoft knew or should have known about the possibility of the damages. The above limitation or exclusion may not apply to you because your state or country may not allow the exclusion or limitation of incidental, consequential or other damages.
```
