# Stage 1: Build (ใช้ SDK ตัวเต็มเพื่อ Compile)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy เฉพาะไฟล์โปรเจกต์มา Restore ก่อน (เพื่อใช้ Layer Caching)
COPY ["DRMCheckIn.csproj", "./"]
RUN dotnet restore "./DRMCheckIn.csproj"

# Copy ไฟล์ที่เหลือทั้งหมดและ Build
COPY . .
RUN dotnet build "DRMCheckIn.csproj" -c Release -o /app/build

# Stage 2: Publish
FROM build AS publish
RUN dotnet publish "DRMCheckIn.csproj" -c Release -o /app/publish /p:UseAppHost=false

# Stage 3: Final (ใช้ Runtime ตัวจิ๋วเพื่อรันแอป)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 5004

ENV ASPNETCORE_URLS=http://+:5004

# Copy ไฟล์ที่ผ่านการ Publish มาใส่ใน Image ตัวจริง
COPY --from=publish /app/publish .

# สั่งรันแอป (เปลี่ยน DRMCheckIn.dll เป็นชื่อไฟล์ DLL ของโปรเจกต์คุณถ้าไม่ตรง)
ENTRYPOINT ["dotnet", "DRMCheckIn.dll"]