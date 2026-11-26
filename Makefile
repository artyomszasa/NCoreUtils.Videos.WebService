# TAG=europe-west1-docker.pkg.dev/hydra-hosting/services/video:8.0.0-00
TAG=europe-west1-docker.pkg.dev/e2-hungary/misc/video:8.0.0-01
TAG_JOB=europe-west1-docker.pkg.dev/e2-hungary/misc/video-job:8.0.0-06

build:
	docker build -t $(TAG) -f Dockerfile .

push: build
	docker push $(TAG)

deploy: push
	gcloud run deploy \
		video-v8 \
		--execution-environment=gen2 \
		--image=$(TAG) \
		--concurrency=4 \
		--cpu=8 \
		--cpu-boost \
		--max-instances=200 \
		--memory=16G \
		--platform=managed \
		--region=europe-west1 \
		--allow-unauthenticated \
		--no-session-affinity \
		--timeout=3600 \
		--service-account=videos@e2-hungary.iam.gserviceaccount.com

build-job:
	docker build -t $(TAG_JOB) -f job.Dockerfile .

push-job: build-job
	docker push $(TAG_JOB)

# deploy-job: push-job
# 	gcloud run jobs create \
# 		video-job-v8 \
# 		--max-retries=1 \
# 		--parallelism=40 \
# 		--region=europe-west1 \
# 		--task-timeout=60m \
# 		--cpu=8 \
# 		--memory=16G \
# 		--image=$(TAG_JOB) \
# 		--service-account=videos@e2-hungary.iam.gserviceaccount.com

deploy-job: push-job
	gcloud run jobs update \
		video-job-v8 \
		--region=europe-west1 \
		--image=$(TAG_JOB)

