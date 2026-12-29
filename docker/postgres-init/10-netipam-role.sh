#!/bin/bash
# Runs once, when Postgres initialises an empty data folder: the app gets its own role that owns the netipam
# database, instead of connecting as the superuser. Existing databases are not touched.
set -e
: "${NETIPAM_DB_PASSWORD:?set NETIPAM_DB_PASSWORD}"
psql -v ON_ERROR_STOP=1 -v pw="$NETIPAM_DB_PASSWORD" --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
CREATE ROLE netipam LOGIN PASSWORD :'pw';
ALTER DATABASE netipam OWNER TO netipam;
SQL
