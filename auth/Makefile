.PHONY: test lint

test:
	dotnet test Auth.slnx

lint:
	dotnet format Auth.slnx --verify-no-changes --exclude src/Auth.Api/Infrastructure/Persistence/Migrations
