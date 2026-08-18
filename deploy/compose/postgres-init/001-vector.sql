-- The Compose image ships pgvector; bootstrap the application database once.
-- docker-entrypoint-initdb.d scripts run only when the PostgreSQL data directory is new.
CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;
