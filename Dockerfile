# 先复制项目声明和锁文件，业务代码修改可以复用依赖还原层。
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY Directory.*.props ./
COPY src/Orbit.Domain/Orbit.Domain.csproj src/Orbit.Domain/packages.lock.json src/Orbit.Domain/
COPY src/Orbit.Application/Orbit.Application.csproj src/Orbit.Application/packages.lock.json src/Orbit.Application/
COPY src/Orbit.Infrastructure/Orbit.Infrastructure.csproj src/Orbit.Infrastructure/packages.lock.json src/Orbit.Infrastructure/
COPY src/Orbit/Orbit.csproj src/Orbit/packages.lock.json src/Orbit/
RUN dotnet restore src/Orbit/Orbit.csproj --locked-mode
COPY src/ src/
RUN dotnet publish src/Orbit/Orbit.csproj -c Release --no-restore -p:UseAppHost=false -o /out

# 运行镜像只复制发布结果，数据和票据密钥分别挂卷。
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /var/lib/orbit/data /var/lib/orbit/keys \
    && chown -R "$APP_UID" /var/lib/orbit \
    && chmod 700 /var/lib/orbit/data /var/lib/orbit/keys
COPY --from=build /out/ ./
ENV ASPNETCORE_URLS=http://0.0.0.0:8848 \
    Orbit__DataDirectory=/var/lib/orbit/data \
    Orbit__KeyDirectory=/var/lib/orbit/keys
EXPOSE 8848
USER $APP_UID
ENTRYPOINT ["dotnet", "Orbit.dll"]
