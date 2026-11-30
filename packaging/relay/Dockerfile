FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
RUN mkdir -p /data && chown app:app /data
COPY . ./
ENV ASPNETCORE_URLS=https://0.0.0.0:8443 \
    Directory__Database=/data/rendezvous.db
USER app
EXPOSE 8443
ENTRYPOINT ["dotnet", "RelaxDesk.Rendezvous.dll"]
