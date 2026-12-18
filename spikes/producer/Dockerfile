FROM python@sha256:5b5fe805d367f8f5a359ded6ab2652b7f9a206453ee6ee789c0045ba6ec15016
RUN pip install --no-cache-dir azure-eventhub==5.15.1 azure-identity==1.27.1
COPY producer.py /app/producer.py
USER 65534:65534
ENTRYPOINT ["python3", "-u", "/app/producer.py"]
