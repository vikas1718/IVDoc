create extension if not exists vector;

create table if not exists files (
  id text primary key,
  project_id uuid not null references public.projects(id) on delete cascade,
  user_id uuid not null references auth.users(id) on delete cascade,
  file_name text not null,
  mime_type text,
  file_size bigint not null default 0,
  storage_path text not null,
  status text not null default 'processing',
  chunk_count integer not null default 0,
  error text,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create table if not exists document_chunks (
  id text primary key,
  project_id uuid not null references public.projects(id) on delete cascade,
  file_id text not null references files(id) on delete cascade,
  user_id uuid not null references auth.users(id) on delete cascade,
  chunk_text text not null,
  embedding vector not null,
  page_number integer,
  metadata jsonb not null default '{}'::jsonb,
  created_at timestamptz not null default now()
);

create table if not exists chat_sessions (
  id text primary key,
  project_id uuid not null references public.projects(id) on delete cascade,
  user_id uuid not null references auth.users(id) on delete cascade,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create table if not exists chat_messages (
  id text primary key,
  session_id text not null references chat_sessions(id) on delete cascade,
  project_id uuid not null references public.projects(id) on delete cascade,
  user_id uuid not null references auth.users(id) on delete cascade,
  role text not null check (role in ('user', 'assistant')),
  content text not null,
  sources jsonb not null default '[]'::jsonb,
  confidence_score double precision,
  created_at timestamptz not null default now()
);

create index if not exists ix_rag_files_project_user on files(project_id, user_id);
create index if not exists ix_document_chunks_project_user_file on document_chunks(project_id, user_id, file_id);
create index if not exists ix_chat_messages_project_user_session on chat_messages(project_id, user_id, session_id, created_at);

alter table files enable row level security;
alter table document_chunks enable row level security;
alter table chat_sessions enable row level security;
alter table chat_messages enable row level security;

drop policy if exists rag_files_project_owner on files;
create policy rag_files_project_owner on files
  using (user_id = auth.uid())
  with check (user_id = auth.uid());

drop policy if exists document_chunks_project_owner on document_chunks;
create policy document_chunks_project_owner on document_chunks
  using (user_id = auth.uid())
  with check (user_id = auth.uid());

drop policy if exists chat_sessions_project_owner on chat_sessions;
create policy chat_sessions_project_owner on chat_sessions
  using (user_id = auth.uid())
  with check (user_id = auth.uid());

drop policy if exists chat_messages_project_owner on chat_messages;
create policy chat_messages_project_owner on chat_messages
  using (user_id = auth.uid())
  with check (user_id = auth.uid());
