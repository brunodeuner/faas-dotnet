FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY CodeNode/CodeNode.csproj CodeNode/
RUN dotnet restore CodeNode/CodeNode.csproj
COPY CodeNode/ CodeNode/
RUN dotnet publish -c Release CodeNode/CodeNode.csproj -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
# Imagem oficial já traz user `app` (UID 1654). Garantir ownership dos binários
# e rodar como non-root pra alinhar com Pod Security Standard restricted.
RUN chown -R app:app /app
USER app
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["./CodeNode"]
