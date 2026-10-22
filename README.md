# USAGE

1. Build
2. Go to CASCHost\bin\[Debug|Release]\net8.0
3. Create directories "wwwroot", "wwwroot\data", "wwwroot\systemfiles", "wwwroot\systemfiles\listfiles"

— wwwroot                       - root folder
— wwwroot\data                  - patch data folder. There you place files, e.g. "wwwroot\data\interface\glues\common\glues-wow-midnightlogo.blp"
— wwwroot\systemfiles           - main system files location
— wwwroot\systemfiles\listfiles - folder designed for custom FileDataID overrides

4. Place your .build.info to wwwroot\systemfiles
4. Edit appsettings.json
5. Run CASCHost.exe

