# gRPC Studio concept

Кроссплатформенный desktop-концепт на .NET 9 и Avalonia. Интерфейс запускается с демонстрационным `UserService`; кнопка «Открыть .proto» загружает собственный файл. Выбор RPC-метода создаёт редактируемое JSON-представление запроса с примерными значениями, включая два элемента для `repeated` полей.

В Solution добавлен локальный ASP.NET Core gRPC сервер на `http://localhost:50051`. Его схема находится в `GrpcTester.Server/Protos/test_services.proto`.

## Запуск

```powershell
dotnet run
```

Во втором терминале запустите сервер:

```powershell
dotnet run --project GrpcTester.Server
```

Откройте в тестере `GrpcTester.Server/Protos/test_services.proto`, чтобы увидеть доступные методы. Сервер слушает HTTP/2 без TLS только на localhost.

## Границы концепта

Клиент выполняет unary gRPC-вызовы по HTTP/2 без TLS или с TLS, сериализует редактируемый JSON в protobuf wire format и показывает JSON-ответ либо gRPC ошибку. Для текущего концепта поддерживаются scalar-поля proto3, repeated-поля, вложенные message и `google.protobuf.Timestamp`. Streaming RPC, enum, map и `oneof` пока не поддерживаются.

Загруженные `.proto` файлы сохраняются вместе с их содержимым, а адрес сервера — в `%LOCALAPPDATA%/GrpcTester/settings.json`. При следующем запуске дерево файлов, сервисов и методов восстанавливается. Удаление файла из дерева также сохраняется.

Пользовательские gRPC metadata задаются в сворачиваемой секции под адресом сервера. Добавляйте отдельные строки `key` / `value`; ключи отправляются в нижнем регистре. Для ключей с окончанием `-bin` значение указывается в Base64. Metadata также сохраняются между запусками.

HTTP/2 без TLS включён только для локальной разработки. Конфигурация соответствует рекомендациям ASP.NET Core для insecure gRPC endpoints ([документация Microsoft](https://learn.microsoft.com/en-us/aspnet/core/grpc/troubleshoot)).
