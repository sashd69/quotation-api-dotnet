# Build
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/QuotationApi/QuotationApi.csproj src/QuotationApi/
RUN dotnet restore src/QuotationApi/QuotationApi.csproj
COPY src/QuotationApi/ src/QuotationApi/
RUN dotnet publish src/QuotationApi/QuotationApi.csproj -c Release -o /app --no-restore

# Run
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_ENVIRONMENT=Production
# The host sets PORT; the app listens on it (see Program.cs).
EXPOSE 10000
USER app
ENTRYPOINT ["dotnet", "QuotationApi.dll"]
