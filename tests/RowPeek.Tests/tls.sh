#!/usr/bin/env bash
set -eu
export MSYS_NO_PATHCONV=1
mkdir -p obj/tls
chmod 700 obj/tls
mkdir -p obj/tls/server
cd obj/tls
for name in ca wrong; do
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=$name" -keyout "$name.key" -out "$name.crt"
done
echo 'subjectAltName=DNS:localhost,IP:127.0.0.1' > san
issue() {
  openssl req -newkey rsa:2048 -nodes -subj "/CN=$2" -keyout "$1.key" -out "$1.csr"
  openssl x509 -req -in "$1.csr" -CA ca.crt -CAkey ca.key -CAcreateserial -days 2 -out "$1.crt" ${3:-}
}
issue server/server localhost "-extfile san"
issue client rowpeek
openssl pkcs12 -export -inkey client.key -in client.crt -out client.pfx -passout pass:keypass
openssl pkcs8 -topk8 -in client.key -out encrypted.key -passout pass:keypass
cp ca.crt server/
echo "CREATE USER IF NOT EXISTS 'rowpeek'@'%' IDENTIFIED BY 'test' REQUIRE X509;" > server/init.sql
echo 'local all all trust
hostssl all rowpeek all cert' > server/hba
chmod 644 server/server.key
docker run --rm -d --name rp23pg -p 127.0.0.1:5442:5432 -v "$PWD/server:/tls:ro" -e POSTGRES_USER=rowpeek -e POSTGRES_PASSWORD=test postgres:16-alpine sh -c 'cp /tls/server.key /tmp/key && chmod 600 /tmp/key && chown postgres /tmp/key && exec docker-entrypoint.sh postgres -c ssl=on -c ssl_ca_file=/tls/ca.crt -c ssl_cert_file=/tls/server.crt -c ssl_key_file=/tmp/key -c hba_file=/tls/hba'
docker run --rm -d --name rp23my -p 127.0.0.1:3316:3306 -v "$PWD/server:/tls:ro" -e MYSQL_RANDOM_ROOT_PASSWORD=yes mysql:8.4 --ssl-ca=/tls/ca.crt --ssl-cert=/tls/server.crt --ssl-key=/tls/server.key --init-file=/tls/init.sql
